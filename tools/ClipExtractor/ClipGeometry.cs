using System.Numerics;
using ValveResourceFormat.ResourceTypes;
using ValveResourceFormat.ResourceTypes.RubikonPhysics.Shapes;
using Mesh = ValveResourceFormat.ResourceTypes.RubikonPhysics.Shapes.Mesh;

internal static class ClipGeometry
{
    public static IReadOnlyList<Group> Extract(PhysAggregateData physics)
    {
        var groups = new SortedDictionary<string, Group>(StringComparer.Ordinal);
        var attributes = physics.CollisionAttributes.Select(attribute =>
            attribute.TryGetValue("m_InteractAsStrings", out var tags) && tags.IsArray
                ? tags.Values.Select(tag => tag.ToString().ToLowerInvariant())
                    .Where(tag => tag.Contains("clip", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : []).ToArray();

        foreach (var part in physics.Parts)
        {
            foreach (var descriptor in part.Shape.Hulls)
            {
                if (FindGroup(descriptor.CollisionAttributeIndex) is { } group)
                    AddHullEdges(group.Edges, descriptor.Shape);
            }
            foreach (var descriptor in part.Shape.Meshes)
            {
                if (FindGroup(descriptor.CollisionAttributeIndex) is { } group)
                    AddMeshEdges(group.Edges, descriptor.Shape);
            }
        }

        return groups.Values.Where(group => group.Edges.Count > 0).ToArray();

        Group? FindGroup(int attributeIndex)
        {
            if ((uint)attributeIndex >= (uint)attributes.Length || attributes[attributeIndex].Length == 0)
                return null;

            var types = attributes[attributeIndex];
            var key = string.Join('\n', types);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new Group(types, []);
                groups.Add(key, group);
            }
            return group;
        }
    }

    private static void AddHullEdges(HashSet<Edge> output, Hull hull)
    {
        var vertices = hull.GetVertexPositions();
        var halfEdges = hull.GetEdges();
        for (var index = 0; index < halfEdges.Length; index++)
        {
            var edge = halfEdges[index];
            if (edge.Twin >= halfEdges.Length || edge.Twin == index || halfEdges[edge.Twin].Twin != index)
                throw new InvalidDataException("Invalid collision hull half-edge links.");

            if (index > edge.Twin) continue;
            AddEdge(output, vertices[edge.Origin], vertices[halfEdges[edge.Twin].Origin]);
        }
    }

    private static void AddMeshEdges(HashSet<Edge> output, Mesh mesh)
    {
        var vertices = mesh.GetVertices();
        var known = new Dictionary<Edge, MeshEdge>();
        foreach (var triangle in mesh.GetTriangles())
        {
            var a = vertices[triangle.X];
            var b = vertices[triangle.Y];
            var c = vertices[triangle.Z];
            if (!Finite(a) || !Finite(b) || !Finite(c))
                throw new InvalidDataException("Invalid collision mesh vertex coordinate.");

            var normal = Vector3.Cross(b - a, c - a);
            if (normal.LengthSquared() == 0) continue;
            normal = Vector3.Normalize(normal);
            Add(a, b, normal);
            Add(b, c, normal);
            Add(c, a, normal);
        }

        foreach (var (edge, adjacent) in known)
        {
            if (adjacent.Show) output.Add(edge);
        }

        void Add(Vector3 start, Vector3 end, Vector3 normal)
        {
            var edge = Edge.Create(start, end);
            if (!known.TryGetValue(edge, out var adjacent))
            {
                known.Add(edge, new MeshEdge(normal, false, false));
                return;
            }

            // Shared coplanar edges are tessellation seams. Keep a fold between different planes.
            known[edge] = adjacent with
            {
                Shared = true,
                Crease = adjacent.Crease || MathF.Abs(Vector3.Dot(adjacent.Normal, normal)) < 0.999999f,
            };
        }
    }

    private static void AddEdge(HashSet<Edge> output, Vector3 start, Vector3 end)
    {
        if (!Finite(start) || !Finite(end))
            throw new InvalidDataException("Invalid collision hull vertex coordinate.");
        if (start != end) output.Add(Edge.Create(start, end));
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public sealed record Group(string[] Types, HashSet<Edge> Edges);

    public readonly record struct Edge(Vector3 Start, Vector3 End)
    {
        public static Edge Create(Vector3 start, Vector3 end)
        {
            var order = start.X.CompareTo(end.X);
            if (order == 0) order = start.Y.CompareTo(end.Y);
            if (order == 0) order = start.Z.CompareTo(end.Z);
            return order < 0 ? new Edge(start, end) : new Edge(end, start);
        }
    }

    private readonly record struct MeshEdge(Vector3 Normal, bool Shared, bool Crease)
    {
        public bool Show => !Shared || Crease;
    }
}
