using System.Numerics;

namespace CS2ShowTriggers;

internal sealed class StaticClipSpatialIndex
{
    private const int LeafSize = 12;
    private readonly CollisionEdge[] _edges;
    private readonly int[] _edgeIndices;
    private readonly Node[] _nodes;

    public StaticClipSpatialIndex(CollisionEdge[] edges, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _edges = edges;
        _edgeIndices = new int[edges.Length];
        if (edges.Length == 0)
        {
            _nodes = [];
            return;
        }

        var centers = new Vector3[edges.Length];
        for (var index = 0; index < edges.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edge = edges[index];
            if (!IsFinite(edge.Start) || !IsFinite(edge.End))
                throw new ArgumentException("Clip edge coordinates must be finite.", nameof(edges));

            _edgeIndices[index] = index;
            centers[index] = edge.Start * 0.5f + edge.End * 0.5f;
        }

        var comparers = new IComparer<int>[]
        {
            Comparer<int>.Create((a, b) => centers[a].X.CompareTo(centers[b].X)),
            Comparer<int>.Create((a, b) => centers[a].Y.CompareTo(centers[b].Y)),
            Comparer<int>.Create((a, b) => centers[a].Z.CompareTo(centers[b].Z))
        };
        var nodes = new List<Node>();
        Build(0, edges.Length);
        _nodes = nodes.ToArray();

        int Build(int first, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var minCenter = min;
            var maxCenter = max;
            for (var i = first; i < first + count; i++)
            {
                var index = _edgeIndices[i];
                var edge = edges[index];
                min = Vector3.Min(min, Vector3.Min(edge.Start, edge.End));
                max = Vector3.Max(max, Vector3.Max(edge.Start, edge.End));
                minCenter = Vector3.Min(minCenter, centers[index]);
                maxCenter = Vector3.Max(maxCenter, centers[index]);
            }

            var node = nodes.Count;
            nodes.Add(default);
            if (count <= LeafSize)
            {
                nodes[node] = new Node(min, max, first, count);
                return node;
            }

            // Split on the widest axis of segment centers, but keep each node's full segment bounds.
            var x = (double)maxCenter.X - minCenter.X;
            var y = (double)maxCenter.Y - minCenter.Y;
            var z = (double)maxCenter.Z - minCenter.Z;
            var axis = x >= y && x >= z ? 0 : y >= z ? 1 : 2;
            if (x != 0 || y != 0 || z != 0) Array.Sort(_edgeIndices, first, count, comparers[axis]);

            var leftCount = count / 2;
            Build(first, leftCount);
            var right = Build(first + leftCount, count - leftCount);
            nodes[node] = new Node(min, max, right, 0);
            return node;
        }
    }

    public void FindWithinRadius(Vector3 center, float radiusSquared, HashSet<int> matches)
    {
        if (_nodes.Length == 0 || !IsFinite(center) || !(radiusSquared >= 0)) return;
        Search(0, center, radiusSquared, matches);
    }

    private void Search(int index, Vector3 center, double radiusSquared, HashSet<int> matches)
    {
        ref readonly var node = ref _nodes[index];
        if (BoundsDistanceSquared(center, node.Min, node.Max) > radiusSquared) return;

        if (node.Count == 0)
        {
            Search(index + 1, center, radiusSquared, matches);
            Search(node.First, center, radiusSquared, matches);
            return;
        }

        for (var i = node.First; i < node.First + node.Count; i++)
        {
            var edgeIndex = _edgeIndices[i];
            if (!matches.Contains(edgeIndex) && SegmentDistanceSquared(center, _edges[edgeIndex]) <= radiusSquared)
                matches.Add(edgeIndex);
        }
    }

    private static double BoundsDistanceSquared(Vector3 point, Vector3 min, Vector3 max)
    {
        var x = (double)point.X - Math.Clamp(point.X, min.X, max.X);
        var y = (double)point.Y - Math.Clamp(point.Y, min.Y, max.Y);
        var z = (double)point.Z - Math.Clamp(point.Z, min.Z, max.Z);
        return x * x + y * y + z * z;
    }

    private static double SegmentDistanceSquared(Vector3 point, CollisionEdge edge)
    {
        // Double arithmetic avoids overflow for large edges. Center the projection on the segment's midpoint.
        var dx = (double)edge.End.X - edge.Start.X;
        var dy = (double)edge.End.Y - edge.Start.Y;
        var dz = (double)edge.End.Z - edge.Start.Z;
        var x = point.X - ((double)edge.Start.X + edge.End.X) * 0.5;
        var y = point.Y - ((double)edge.Start.Y + edge.End.Y) * 0.5;
        var z = point.Z - ((double)edge.Start.Z + edge.End.Z) * 0.5;
        var lengthSquared = dx * dx + dy * dy + dz * dz;
        var t = lengthSquared == 0 ? 0 : Math.Clamp((x * dx + y * dy + z * dz) / lengthSquared, -0.5, 0.5);
        x -= t * dx;
        y -= t * dy;
        z -= t * dz;
        return x * x + y * y + z * z;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    // A leaf stores a range of edge indices; a branch stores its right child and its left child immediately follows it.
    private readonly record struct Node(Vector3 Min, Vector3 Max, int First, int Count);
}
