using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CS2ShowTriggers;

internal sealed class StaticClipGeometry
{
    private const long MaxJsonBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly TypedEdges[] _groups;

    public CollisionEdge[] Edges { get; }
    public string[] Types { get; }
    public StaticClipSpatialIndex SpatialIndex { get; }

    private StaticClipGeometry(CollisionEdge[] edges, string[] types, TypedEdges[] groups, CancellationToken cancellationToken)
    {
        Edges = edges;
        Types = types;
        _groups = groups;
        SpatialIndex = new StaticClipSpatialIndex(edges, cancellationToken);
    }

    public int[] GetEdgeIndices(Predicate<string> isTypeEnabled)
    {
        bool[]? selected = null;
        var count = 0;
        foreach (var group in _groups)
        {
            if (!Array.Exists(group.Types, isTypeEnabled)) continue;

            selected ??= new bool[Edges.Length];
            foreach (var index in group.EdgeIndices)
            {
                if (selected[index]) continue;
                selected[index] = true;
                count++;
            }
        }

        if (selected is null) return [];

        var indices = new int[count];
        var position = 0;
        for (var index = 0; index < selected.Length; index++)
        {
            if (selected[index]) indices[position++] = index;
        }
        return indices;
    }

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
        var unique = new Dictionary<CollisionEdge, int>();
        var types = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<TypedEdges>();
        foreach (var group in data.Groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group?.Types is not { Length: > 0 } || group.Edges is null
                || group.Types.Any(type => string.IsNullOrWhiteSpace(type) || !type.Contains("clip", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Invalid Clip group.");
            }

            types.UnionWith(group.Types);
            var indices = new HashSet<int>();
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
                if (!unique.TryGetValue(edge, out var index)
                    && !unique.TryGetValue(new CollisionEdge(end, start), out index))
                {
                    index = edges.Count;
                    unique.Add(edge, index);
                    edges.Add(edge);
                }
                indices.Add(index);
            }
            if (indices.Count > 0)
            {
                groups.Add(new TypedEdges(group.Types, indices.ToArray()));
            }
        }

        return new StaticClipGeometry(edges.ToArray(), types.ToArray(), groups.ToArray(), cancellationToken);
    }

    private sealed record TypedEdges(string[] Types, int[] EdgeIndices);

    private sealed record ClipFile(
        [property: JsonRequired] int Version, [property: JsonRequired] string Map, [property: JsonRequired] ClipGroup[] Groups);

    private sealed record ClipGroup([property: JsonRequired] string[] Types, [property: JsonRequired] float[][] Edges);
}
