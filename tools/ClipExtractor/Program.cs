using System.Text.Json;
using SteamDatabase.ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

if (args.Length != 3 || args[0].Length == 0 || !args[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
{
    Console.Error.WriteLine("Usage: CS2-ShowTriggers-ClipExtractor <map-name> <map-vpk-path> <output-json-path>");
    return 2;
}

try
{
    var map = args[0];
    var input = Path.GetFullPath(args[1]);
    var output = Path.GetFullPath(args[2]);
    if (Path.GetExtension(output) != ".json")
    {
        throw new ArgumentException("The output path must use a .json extension.");
    }

    ReportProgress("opening-vpk");
    using var outer = new Package();
    outer.Read(input);
    var physicsPath = $"maps/{map}/world_physics";
    var package = outer;
    var nested = outer.FindEntry($"maps/{map}.vpk");
    using var mapStream = nested is null ? null : OpenEntry(outer, nested);
    using var mapPackage = mapStream is null ? null : new Package();
    if (mapPackage is not null && mapStream is not null)
    {
        mapPackage.SetFileName($"{map}.vpk");
        mapPackage.Read(mapStream);
        package = mapPackage;
    }

    ReportProgress("reading-physics");
    var physicsEntry = package.FindEntry(physicsPath + ".vmdl_c")
        ?? package.FindEntry(physicsPath + ".vphys_c")
        ?? throw new InvalidDataException($"No {physicsPath}.vmdl_c or .vphys_c in '{input}'.");
    using var physicsStream = OpenEntry(package, physicsEntry);
    using var resource = new Resource { FileName = physicsEntry.GetFullPath() };
    resource.Read(physicsStream);
    var physics = resource.GetBlockByType(BlockType.PHYS) as PhysAggregateData
        ?? resource.DataBlock as PhysAggregateData
        ?? throw new InvalidDataException($"{physicsEntry.GetFullPath()} has no physics data.");

    ReportProgress("extracting-edges");
    var groups = ClipGeometry.Extract(physics);

    ReportProgress("writing-json");
    WriteJsonAtomically(output, map, groups);
    Console.WriteLine($"Exported {groups.Sum(group => group.Edges.Count)} clip edges in {groups.Count} type groups for {map}.");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Could not export clip geometry: {exception.Message}");
    return 1;
}

static void ReportProgress(string stage)
{
    Console.Out.WriteLine($"SHOWTRIGGERS_CLIP_PROGRESS {stage}");
    Console.Out.Flush();
}

static Stream OpenEntry(Package package, PackageEntry entry)
{
    var mapped = package.GetMemoryMappedStreamIfPossible(entry);
    if (mapped is not null) return mapped;

    package.ReadEntry(entry, out byte[] data, validateCrc: true);
    return new MemoryStream(data, writable: false);
}

static void WriteJsonAtomically(string path, string map, IReadOnlyList<ClipGeometry.Group> groups)
{
    var directory = Path.GetDirectoryName(path)!;
    Directory.CreateDirectory(directory);
    var temporary = path + ".tmp";
    try
    {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteNumber("version", 1);
            json.WriteString("map", map);
            json.WriteStartArray("groups");
            foreach (var group in groups)
            {
                json.WriteStartObject();
                json.WriteStartArray("types");
                foreach (var type in group.Types) json.WriteStringValue(type);
                json.WriteEndArray();
                json.WriteStartArray("edges");
                foreach (var edge in group.Edges)
                {
                    json.WriteStartArray();
                    json.WriteNumberValue(edge.Start.X);
                    json.WriteNumberValue(edge.Start.Y);
                    json.WriteNumberValue(edge.Start.Z);
                    json.WriteNumberValue(edge.End.X);
                    json.WriteNumberValue(edge.End.Y);
                    json.WriteNumberValue(edge.End.Z);
                    json.WriteEndArray();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        File.Move(temporary, path, overwrite: true);
    }
    finally
    {
        File.Delete(temporary);
    }
}
