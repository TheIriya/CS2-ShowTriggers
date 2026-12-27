using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CS2ShowTriggers;

internal sealed class StaticClipGeometry(CollisionEdge[] edges, string[] types)
{
    private const long MaxJsonBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public CollisionEdge[] Edges { get; } = edges;
    public string[] Types { get; } = types;

    public static StaticClipGeometry Read(string path, string map, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxJsonBytes) throw new InvalidDataException("Clip JSON exceeds 128 MiB.");
        var data = JsonSerializer.Deserialize<ClipFile>(stream, JsonOptions);
        if (data is not { Version: 1, Groups: not null }
            || !string.Equals(data.Map, map, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Clip JSON does not match the map or format version.");
        }

        var edges = new List<CollisionEdge>();
        var unique = new HashSet<CollisionEdge>();
        var types = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in data.Groups)
        {
            if (group?.Types is not { Length: > 0 } || group.Edges is null
                || group.Types.Any(type => string.IsNullOrWhiteSpace(type) || !type.Contains("clip", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Invalid Clip group.");
            }

            types.UnionWith(group.Types);
            foreach (var coordinates in group.Edges)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (coordinates is not { Length: 6 } || !Array.TrueForAll(coordinates, float.IsFinite))
                    throw new InvalidDataException("Invalid Clip edge.");

                var start = new Vector3(coordinates[0], coordinates[1], coordinates[2]);
                var end = new Vector3(coordinates[3], coordinates[4], coordinates[5]);
                var deltaSquared = Vector3.DistanceSquared(start, end);
                if (!float.IsFinite(deltaSquared)) throw new InvalidDataException("Invalid Clip edge length.");
                if (deltaSquared == 0) continue;

                var edge = new CollisionEdge(start, end);
                if (!unique.Contains(new CollisionEdge(end, start)) && unique.Add(edge)) edges.Add(edge);
            }
        }

        return new StaticClipGeometry(edges.ToArray(), types.ToArray());
    }

    private sealed record ClipFile(
        [property: JsonRequired] int Version, [property: JsonRequired] string Map, [property: JsonRequired] ClipGroup[] Groups);

    private sealed record ClipGroup([property: JsonRequired] string[] Types, [property: JsonRequired] float[][] Edges);
}
