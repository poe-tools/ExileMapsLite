using System.Numerics;
using GameOffsets2.Native;

namespace ExileMapsLite;

public enum NodeState : byte { Hidden, Locked, Unlocked, Visited }

public readonly record struct AtlasNode(Vector2i Coord, Vector3 Pos, NodeState State, string[] Content, Vector4 IconBox);

public readonly record struct AtlasEdge(int A, int B, Vector3[] Curve);

public readonly record struct NodeBox(int Node, Vector4 Box);

public sealed record AtlasGraph(AtlasNode[] Nodes, AtlasEdge[] Edges, Dictionary<Vector2i, int> Index, NodeBox[] Buttons)
{
    public static readonly AtlasGraph Empty = new([], [], [], []);
}

public static class Spline
{
    public static Vector3[] Sample(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, int steps)
    {
        Coefficients(p0, p1, p2, p3, out var a, out var b, out var c, out var d);
        var pts = new Vector3[steps + 1];
        for (int s = 0; s <= steps; s++)
        {
            float t = (float)s / steps;
            pts[s] = ((a * t + b) * t + c) * t + d;
        }
        pts[0] = p1;
        pts[steps] = p2;
        return pts;
    }

    static void Coefficients(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, out Vector3 a, out Vector3 b, out Vector3 c, out Vector3 d)
    {
        const float eps = 5e-2f;
        Vector3 dp0 = p1 - p0, dp1 = p2 - p1, dp2 = p3 - p2;
        float dt0 = dp0.Length(), dt1 = dp1.Length(), dt2 = dp2.Length();
        d = p1;

        if (dt1 < eps) { a = b = c = Vector3.Zero; return; }

        Vector3 m1 = dt0 < eps ? Vector3.Zero : Vector3.Lerp(dp0 * (dt1 / dt0), dp1, dt0 / (dt0 + dt1));
        Vector3 m2 = dt2 < eps ? Vector3.Zero : Vector3.Lerp(dp1, dp2 * (dt1 / dt2), dt1 / (dt1 + dt2));

        if (dt0 < eps && dt2 < eps) { a = b = Vector3.Zero; c = dp1; return; }
        if (dt0 < eps) { a = Vector3.Zero; b = p1 - p2 + m2; c = -2f * p1 + 2f * p2 - m2; return; }
        if (dt2 < eps) { a = Vector3.Zero; b = -p1 + p2 - m1; c = m1; return; }

        a = 2f * p1 - 2f * p2 + m1 + m2;
        b = -3f * p1 + 3f * p2 - 2f * m1 - m2;
        c = m1;
    }
}
