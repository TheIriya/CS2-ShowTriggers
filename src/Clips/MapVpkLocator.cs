using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CS2ShowTriggers;

internal sealed class AmbiguousWorkshopMapException(string mapName, IReadOnlyList<string> workshopIds)
    : IOException($"多个创意工坊项目包含 {mapName}，请选择工坊 ID（{string.Join(", ", workshopIds)}）。")
{
    public string MapName { get; } = mapName;
    public IReadOnlyList<string> WorkshopIds { get; } = workshopIds;
}

internal static class MapVpkLocator
{
    public static (string MapName, string VpkPath) Locate(
        string gameDirectory, string currentMap, string? overrideVpkPath, CancellationToken cancellationToken,
        IReadOnlyList<string>? mountedWorkshopIds = null, string? selectedWorkshopId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var game = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDirectory)));
        var csgo = game.Name.Equals("csgo", StringComparison.OrdinalIgnoreCase)
            ? game.FullName : Path.Combine(game.FullName, "csgo");
        var (name, workshopId) = ParseMap(currentMap);

        if (selectedWorkshopId is null && !string.IsNullOrWhiteSpace(overrideVpkPath))
        {
            var path = overrideVpkPath.Trim().Replace("{map}", name).Replace('\\', '/');
            if (!path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase) || path.StartsWith("//")
                || (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
                || (!Path.IsPathRooted(path) && path.Split('/').Contains("..")))
            {
                throw new ArgumentException("地图路径必须是本地绝对路径或相对于 game/csgo 的 .vpk 文件。");
            }

            var fullPath = Path.GetFullPath(path, csgo);
            if (!File.Exists(fullPath)) throw new FileNotFoundException("指定的地图 VPK 不存在。", fullPath);
            return (name, fullPath);
        }

        var roots = WorkshopRoots(csgo).ToArray();
        if ((selectedWorkshopId ?? workshopId) is { } requiredId)
        {
            if (!IsWorkshopId(requiredId)) throw new ArgumentException("创意工坊 ID 无效。");
            var path = FindById(roots, requiredId, name, cancellationToken);
            return (name, path ?? throw new FileNotFoundException($"创意工坊项目 {requiredId} 中找不到地图 {name}。"));
        }

        var matches = new Dictionary<string, string>();
        if (mountedWorkshopIds is not null)
        {
            // The server may also have unrelated add-ons mounted alongside the active map.
            foreach (var id in mountedWorkshopIds)
            {
                if (!IsWorkshopId(id) || matches.ContainsKey(id)) continue;
                if (FindById(roots, id, name, cancellationToken) is { } path) matches.Add(id, path);
            }
            if (matches.Count == 1) return (name, matches.Values.Single());
            if (matches.Count > 1) throw new AmbiguousWorkshopMapException(name, matches.Keys.ToArray());
        }

        if (FindFile(Path.Combine(csgo, "maps"), name) is { } local)
        {
            return (name, local);
        }

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            foreach (var folder in Directory.EnumerateDirectories(root, "*", new EnumerationOptions()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Path.GetFileName(folder);
                if (!IsWorkshopId(id) || matches.ContainsKey(id)) continue;
                if (FindWorkshopMap(folder, id, name) is { } path) matches.Add(id, path);
            }
        }

        if (matches.Count == 0) throw new FileNotFoundException($"找不到地图 {currentMap} 的 VPK。");
        if (matches.Count > 1) throw new AmbiguousWorkshopMapException(name, matches.Keys.ToArray());
        return (name, matches.Values.Single());
    }

    private static string? FindById(string[] roots, string id, string name, CancellationToken cancellationToken)
    {
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FindWorkshopMap(Path.Combine(root, id), id, name) is { } path) return path;
        }
        return null;
    }

    private static string? FindWorkshopMap(string folder, string id, string name)
    {
        if (name != id && FindFile(folder, name) is { } direct) return direct;
        var package = FindFile(folder, id);
        return package is not null && ContainsMap(package, name) ? package : null;
    }

    public static bool SameMap(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            var (firstName, firstId) = ParseMap(first);
            var (secondName, secondId) = ParseMap(second);
            return firstName.Equals(secondName, StringComparison.OrdinalIgnoreCase)
                && (firstId is null || secondId is null || firstId == secondId);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static (string Name, string? WorkshopId) ParseMap(string currentMap)
    {
        var path = currentMap.Trim().Replace('\\', '/');
        if (path.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) path = path[5..];
        var parts = path.Split('/');
        string? workshopId = null;
        if (parts.Length == 3 && parts[0].Equals("workshop", StringComparison.OrdinalIgnoreCase)
            && IsWorkshopId(parts[1]))
        {
            workshopId = parts[1];
        }
        else if (parts.Length != 1)
        {
            throw new ArgumentException("地图路径格式无效。");
        }

        var name = parts[^1];
        foreach (var extension in new[] { "_dir.vpk", ".vpk", ".vmap_c", ".vmap", ".bsp" })
        {
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
            name = name[..^extension.Length];
            break;
        }
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ArgumentException("地图名称仅支持英文字母、数字、下划线和连字符。");

        return (name, workshopId);
    }

    public static bool IsWorkshopId(string id) =>
        id is { Length: > 0 and <= 20 } && id[0] != '0' && id.All(char.IsAsciiDigit)
        && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static string? FindFile(string folder, string name)
    {
        var path = Path.Combine(folder, name + ".vpk");
        if (File.Exists(path)) return path;
        path = Path.Combine(folder, name + "_dir.vpk");
        return File.Exists(path) ? path : null;
    }

    private static IEnumerable<string> WorkshopRoots(string csgo)
    {
        yield return Path.Combine(csgo, "maps", "workshop");
        var game = Directory.GetParent(csgo)!;
        var content = Path.Combine("steamapps", "workshop", "content", "730");
        yield return Path.Combine(csgo, content);
        yield return Path.Combine(game.FullName, "bin", OperatingSystem.IsWindows() ? "win64" : "linuxsteamrt64", content);
        // SteamCMD installs can keep steamapps beside game, while Steam uses steamapps/common/<title>/game.
        yield return Path.Combine(game.FullName, content);
        if (game.Parent is { } install)
        {
            yield return Path.Combine(install.FullName, content);
            if (install.Parent is { } parent)
                yield return Path.Combine(parent.FullName, content);
            if (install.Parent?.Parent is { } steamApps && steamApps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(steamApps.FullName, "workshop", "content", "730");
        }
    }

    // Match a nested map or a directly packed world_physics resource using only the VPK index.
    private static bool ContainsMap(string path, string name)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != 0x55AA1234) return false;
            var version = reader.ReadUInt32();
            var size = reader.ReadInt32();
            if (version is not (1 or 2) || size is <= 0 or > 16 * 1024 * 1024) return false;
            if (version == 2) stream.Position = 28;
            if (size > stream.Length - stream.Position) return false;

            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                stream.ReadExactly(buffer.AsSpan(0, size));
                ReadOnlySpan<byte> index = buffer.AsSpan(0, size);
                while (ReadName(ref index) is { IsEmpty: false } type)
                {
                    var physics = type.SequenceEqual("vmdl_c"u8) || type.SequenceEqual("vphys_c"u8);
                    while (ReadName(ref index) is { IsEmpty: false } directory)
                    {
                        var maps = type.SequenceEqual("vpk"u8) && directory.SequenceEqual("maps"u8);
                        var world = physics && directory.StartsWith("maps/"u8)
                            && name.Equals(Encoding.UTF8.GetString(directory[5..]), StringComparison.OrdinalIgnoreCase);
                        while (ReadName(ref index) is { IsEmpty: false } file)
                        {
                            if (index.Length < 18 || BinaryPrimitives.ReadUInt16LittleEndian(index[16..]) != 0xffff)
                                return false;
                            var length = 18 + BinaryPrimitives.ReadUInt16LittleEndian(index[4..]);
                            if (length > index.Length) return false;
                            if (world && file.SequenceEqual("world_physics"u8)) return true;
                            if (maps && name.Equals(Encoding.UTF8.GetString(file), StringComparison.OrdinalIgnoreCase))
                                return true;
                            index = index[length..];
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unrelated item can be missing or updating during a Workshop scan.
        }
        return false;
    }

    private static ReadOnlySpan<byte> ReadName(ref ReadOnlySpan<byte> index)
    {
        var end = index.IndexOf((byte)0);
        if (end < 0) throw new EndOfStreamException();
        var value = index[..end];
        index = index[(end + 1)..];
        return value;
    }
}
