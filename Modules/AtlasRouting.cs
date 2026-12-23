using System.Numerics;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

internal static class AtlasRouting
{
    public const int CurvePointCount = 25;
    const string DeadEndName = "Site of the Chosen";

    public static bool Done(DynAtlas dy, int id) => id >= 0 && id < dy.Count && dy.State[id] == (byte)NodeState.Visited;

    public static bool Completed(StaticAtlas st, DynAtlas dy, int id) => id >= 0 && id < st.Count && id < dy.Count && (dy.Flags[id] & NodeFlag.Dead) == 0 && Done(dy, id);

    public static bool Navigable(StaticAtlas st, DynAtlas dy, int id)
    {
        var read = id < dy.Count;
        if (read && (dy.Flags[id] & NodeFlag.Dead) != 0)
            return false;
        var hidden = !read || dy.State[id] == (byte)NodeState.Hidden;
        return !hidden || st.BiomeId[id] != "BreachCity";
    }

    public static bool DeadEnd(StaticAtlas st, int id) => id < st.Count && st.Name[id] == DeadEndName;

    public static bool Locked(QuestLocks locks, int id) => locks != null && locks.IsLocked(id);

    public static void BuildSteps(StaticAtlas st, DynAtlas dy, QuestLocks locks, out int[] steps, out int[] parent, out int[] parentEdge)
    {
        var count = st.Count;
        steps = new int[count];
        parent = new int[count];
        parentEdge = new int[count];
        Array.Fill(steps, -1);
        Array.Fill(parent, -1);
        Array.Fill(parentEdge, -1);

        var queue = new Queue<int>();
        for (var id = 0; id < count; id++)
        {
            if (!Done(dy, id) || !Navigable(st, dy, id) || DeadEnd(st, id) || Locked(locks, id))
                continue;
            steps[id] = 0;
            queue.Enqueue(id);
        }

        while (queue.TryDequeue(out var id))
        {
            if (DeadEnd(st, id) || Locked(locks, id))
                continue;
            for (var k = st.AdjOffset[id]; k < st.AdjOffset[id + 1] && k < st.AdjEdge.Length; k++)
            {
                var edge = st.AdjEdge[k];
                if (edge >= st.EdgeCount || (st.EdgeA[edge] != id && st.EdgeB[edge] != id))
                    continue;
                var next = st.EdgeA[edge] == id ? st.EdgeB[edge] : st.EdgeA[edge];
                if (next >= count || steps[next] >= 0 || !Navigable(st, dy, next))
                    continue;
                steps[next] = steps[id] + 1;
                parent[next] = id;
                parentEdge[next] = edge;
                queue.Enqueue(next);
            }
        }
    }

    public static int SegmentPoints(StaticAtlas st, Camera.CameraSnapshot camera, Vector2[] screen, int from, int to, int edge, Vector2[] buffer)
    {
        var start = screen[from];
        var offset = edge >= 0 && edge < st.EdgeCurveOffset.Length ? st.EdgeCurveOffset[edge] : -1;
        if (offset < 0 || offset + CurvePointCount > st.CurvePoints.Length)
        {
            buffer[0] = start;
            buffer[1] = screen[to];
            return 2;
        }

        for (var k = 0; k < CurvePointCount; k++)
            buffer[k] = camera.WorldToScreen(st.CurvePoints[offset + k]);
        if (Vector2.DistanceSquared(buffer[0], start) > Vector2.DistanceSquared(buffer[CurvePointCount - 1], start))
            Array.Reverse(buffer, 0, CurvePointCount);
        return CurvePointCount;
    }

    public static int NodeAtCursor(StaticAtlas st, DynAtlas dy, Vector2[] screen)
    {
        var mouse = ImGui.GetMousePos();
        var best = -1;
        var bestDistance = float.MaxValue;
        var n = Math.Min(Math.Min(dy.Count, st.Count), screen.Length);
        for (var id = 0; id < n; id++)
        {
            if ((dy.Flags[id] & (NodeFlag.HasPos | NodeFlag.Ghost | NodeFlag.Dead)) != NodeFlag.HasPos)
                continue;
            var distance = Vector2.DistanceSquared(mouse, screen[id]);
            if (distance >= bestDistance)
                continue;
            best = id;
            bestDistance = distance;
        }

        return best;
    }

    public sealed class PathFinder
    {
        const long HopScale = 100000;

        long[] best = [];
        int[] prev = [], prevEdge = [];
        bool[] single = [];
        int singleSet = -1;
        readonly PriorityQueue<int, long> queue = new();

        public bool Find(StaticAtlas st, DynAtlas dy, QuestLocks locks, bool[] sources, int target, List<int> nodes, List<int> edges, out int cost)
        {
            if (single.Length < st.Count)
            {
                single = new bool[st.Count];
                singleSet = -1;
            }

            if (singleSet >= 0 && singleSet < single.Length)
                single[singleSet] = false;
            singleSet = -1;
            if (target >= 0 && target < single.Length)
            {
                single[target] = true;
                singleSet = target;
            }

            return Find(st, dy, locks, sources, single, nodes, edges, out cost, out _);
        }

        public bool Find(StaticAtlas st, DynAtlas dy, QuestLocks locks, bool[] sources, bool[] targets, List<int> nodes, List<int> edges, out int cost, out int reached)
        {
            nodes.Clear();
            edges.Clear();
            cost = 0;
            reached = -1;

            var count = st.Count;
            if (best.Length < count)
            {
                best = new long[count];
                prev = new int[count];
                prevEdge = new int[count];
            }

            Array.Fill(best, long.MaxValue, 0, count);
            queue.Clear();

            for (var id = 0; id < count && id < sources.Length; id++)
            {
                if (!sources[id] || DeadEnd(st, id) || Locked(locks, id))
                    continue;
                best[id] = 0;
                prev[id] = -1;
                prevEdge[id] = -1;
                queue.Enqueue(id, 0);
            }

            while (queue.TryDequeue(out var id, out var key))
            {
                if (key > best[id])
                    continue;
                if (id < targets.Length && targets[id])
                {
                    reached = id;
                    break;
                }

                if (DeadEnd(st, id) || Locked(locks, id))
                    continue;
                var stepCost = key / HopScale;
                var hops = key % HopScale;
                for (var k = st.AdjOffset[id]; k < st.AdjOffset[id + 1] && k < st.AdjEdge.Length; k++)
                {
                    var edge = st.AdjEdge[k];
                    if (edge >= st.EdgeCount || (st.EdgeA[edge] != id && st.EdgeB[edge] != id))
                        continue;
                    var next = st.EdgeA[edge] == id ? st.EdgeB[edge] : st.EdgeA[edge];
                    if (next >= count || !Navigable(st, dy, next))
                        continue;
                    var enter = next < sources.Length && sources[next] ? 0 : 1;
                    var nextKey = (stepCost + enter) * HopScale + hops + 1;
                    if (nextKey >= best[next])
                        continue;
                    best[next] = nextKey;
                    prev[next] = id;
                    prevEdge[next] = edge;
                    queue.Enqueue(next, nextKey);
                }
            }

            if (reached < 0)
                return false;

            for (var at = reached; at >= 0; at = prev[at])
            {
                nodes.Add(at);
                if (prev[at] >= 0)
                    edges.Add(prevEdge[at]);
            }

            nodes.Reverse();
            edges.Reverse();
            foreach (var node in nodes)
                if (!(node < sources.Length && sources[node]))
                    cost++;
            return true;
        }
    }
}
