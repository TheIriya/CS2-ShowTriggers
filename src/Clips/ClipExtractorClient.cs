using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CS2ShowTriggers;

internal enum ClipExtractionStage
{
    LocatingVpk,
    ReadingCache,
    OpeningVpk,
    ReadingPhysics,
    ExtractingEdges,
    WritingJson,
    ValidatingJson
}

internal static class ClipExtractorClient
{
    public static string ExecutablePath(string moduleDirectory) =>
        Path.Combine(moduleDirectory, "clip-extractor",
            OperatingSystem.IsWindows() ? "CS2-ShowTriggers-ClipExtractor.exe" : "CS2-ShowTriggers-ClipExtractor");

    public static async Task<StaticClipGeometry> Load(
        string moduleDirectory, string gameDirectory, string currentMap, bool force, CancellationToken cancellationToken,
        Action<ClipExtractionStage>? reportProgress = null, IReadOnlyList<string>? mountedWorkshopIds = null,
        string? selectedWorkshopId = null)
    {
        var executable = ExecutablePath(moduleDirectory);
        var overridePath = Environment.GetEnvironmentVariable("CS2_SHOWTRIGGERS_MAP_VPK");
        var (map, vpkPath) = MapVpkLocator.Locate(gameDirectory, currentMap, overridePath, cancellationToken,
            mountedWorkshopIds, selectedWorkshopId);
        var fingerprint = Fingerprint(vpkPath, executable);
        var cacheDirectory = Path.Combine(moduleDirectory, "clip-cache");
        var cachePath = Path.Combine(cacheDirectory, $"{map}.{fingerprint}.json");
        if (!force && File.Exists(cachePath))
        {
            reportProgress?.Invoke(ClipExtractionStage.ReadingCache);
            try
            {
                return StaticClipGeometry.Read(cachePath, map, cancellationToken);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException)
            {
                // Regenerate a missing, partially written or older-format cache entry.
            }
        }

        Directory.CreateDirectory(cacheDirectory);
        var pending = Path.Combine(cacheDirectory, $".{map}.{Guid.NewGuid():N}.tmp.json");
        try
        {
            reportProgress?.Invoke(ClipExtractionStage.OpeningVpk);
            await Extract(executable, map, vpkPath, pending, cancellationToken, reportProgress);
            reportProgress?.Invoke(ClipExtractionStage.ValidatingJson);
            var geometry = StaticClipGeometry.Read(pending, map, cancellationToken);
            if (Fingerprint(vpkPath, executable) != fingerprint)
                throw new IOException("The VPK or extractor changed while it was being read. Run extraction again.");

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, cachePath, overwrite: true);
            return geometry;
        }
        finally
        {
            File.Delete(pending);
            File.Delete(pending + ".tmp");
        }
    }

    private static async Task Extract(string executable, string map, string vpk, string output,
        CancellationToken cancellationToken, Action<ClipExtractionStage>? reportProgress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add(map);
        process.StartInfo.ArgumentList.Add(vpk);
        process.StartInfo.ArgumentList.Add(output);
        if (!process.Start()) throw new IOException("Could not start the Clip extractor.");
        var errors = process.StandardError.ReadToEndAsync();
        var progress = ReadProgress(process.StandardOutput, reportProgress);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await progress;
            var stderr = (await errors).Trim();
            if (process.ExitCode != 0)
                throw new IOException($"Clip extractor exited with code {process.ExitCode}. {stderr}");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            await progress;
            await errors;
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Clip extraction exceeded two minutes.");
        }
    }

    private static async Task ReadProgress(StreamReader output, Action<ClipExtractionStage>? reportProgress)
    {
        while (await output.ReadLineAsync() is { } line)
        {
            var stage = line switch
            {
                "SHOWTRIGGERS_CLIP_PROGRESS opening-vpk" => ClipExtractionStage.OpeningVpk,
                "SHOWTRIGGERS_CLIP_PROGRESS reading-physics" => ClipExtractionStage.ReadingPhysics,
                "SHOWTRIGGERS_CLIP_PROGRESS extracting-edges" => ClipExtractionStage.ExtractingEdges,
                "SHOWTRIGGERS_CLIP_PROGRESS writing-json" => ClipExtractionStage.WritingJson,
                _ => (ClipExtractionStage?)null
            };
            if (stage.HasValue) reportProgress?.Invoke(stage.Value);
        }
    }

    private static string Fingerprint(string vpkPath, string executable)
    {
        var stamp = new StringBuilder("clip-geometry-v1\n");
        AppendFile(stamp, executable);
        var extractorDll = Path.ChangeExtension(executable, ".dll");
        if (File.Exists(extractorDll)) AppendFile(stamp, extractorDll);

        AppendFile(stamp, vpkPath);
        if (Path.GetFileNameWithoutExtension(vpkPath).EndsWith("_dir", StringComparison.OrdinalIgnoreCase))
        {
            var archive = Path.GetFileNameWithoutExtension(vpkPath)[..^4];
            var folder = Path.GetDirectoryName(vpkPath)!;
            foreach (var chunk in Directory.EnumerateFiles(folder, $"{archive}_???.vpk").Order(StringComparer.Ordinal))
            {
                AppendFile(stamp, chunk);
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())))[..20].ToLowerInvariant();
    }

    private static void AppendFile(StringBuilder stamp, string path)
    {
        var file = new FileInfo(path);
        stamp.Append(file.FullName).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
    }
}
