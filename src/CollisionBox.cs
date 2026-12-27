using System.Numerics;

namespace CS2ShowTriggers;

internal readonly record struct CollisionEdge(Vector3 Start, Vector3 End);

internal readonly record struct CollisionBox(Vector3 Origin, Quaternion Rotation, Vector3 Mins, Vector3 Maxs)
{
    public const int FaceEdges = 4;
    public const int BoxEdges = 12;

    public static bool TryCreate(Vector3 origin, Vector3 angles, Vector3 mins, Vector3 maxs, out CollisionBox box)
    {
        box = default;
        var size = maxs - mins;
        if (!float.IsFinite(origin.LengthSquared()) || !float.IsFinite(angles.LengthSquared())
            || !float.IsFinite(size.LengthSquared()) || size.X <= 0 || size.Y <= 0 || size.Z <= 0)
        {
            return false;
        }

        // Source QAngle stores pitch, yaw, roll in degrees.
        const float radiansPerDegree = MathF.PI / 180f;
        var rotation = angles == Vector3.Zero ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angles.Y * radiansPerDegree)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles.X * radiansPerDegree)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.Z * radiansPerDegree);
        box = new CollisionBox(origin, rotation, mins, maxs);
        return true;
    }

    public float DistanceSquared(Vector3 point)
    {
        var local = Vector3.Transform(point - Origin, Quaternion.Conjugate(Rotation));
        return Vector3.DistanceSquared(local, Vector3.Clamp(local, Mins, Maxs));
    }

    // Start at the largest face, so lite mode can draw just that face.
    public void WriteEdges(Span<CollisionEdge> edges)
    {
        var size = Maxs - Mins;
        var x = Vector3.Transform(new Vector3(size.X, 0, 0), Rotation);
        var y = Vector3.Transform(new Vector3(0, size.Y, 0), Rotation);
        var z = Vector3.Transform(new Vector3(0, 0, size.Z), Rotation);
        if (size.X < size.Z && size.X <= size.Y)
        {
            (x, z) = (z, x);
        }
        else if (size.Y < size.Z)
        {
            (y, z) = (z, y);
        }

        var corner = Origin + Vector3.Transform(Mins, Rotation);
        WriteFace(edges, corner + z, x, y);
        if (edges.Length == FaceEdges) return;

        WriteFace(edges[FaceEdges..], corner, x, y);
        for (var i = 0; i < FaceEdges; i++)
        {
            edges[2 * FaceEdges + i] = new CollisionEdge(edges[i].Start, edges[FaceEdges + i].Start);
        }
    }

    private static void WriteFace(Span<CollisionEdge> edges, Vector3 corner, Vector3 x, Vector3 y)
    {
        edges[0] = new CollisionEdge(corner, corner + x);
        edges[1] = new CollisionEdge(corner + x, corner + x + y);
        edges[2] = new CollisionEdge(corner + x + y, corner + y);
        edges[3] = new CollisionEdge(corner + y, corner);
    }
}
