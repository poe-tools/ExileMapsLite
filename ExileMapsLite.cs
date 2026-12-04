using System.Numerics;
using System.Runtime.InteropServices;
using ExileCore2;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite : BaseSettingsPlugin<ExileMapsLiteSettings>
{
    #region Lifecycle

    const int CountCheckMs = 250;

    volatile AtlasGraph graph = AtlasGraph.Empty;
    volatile bool refreshing;
    volatile bool resetCaches;
    long lastRefreshMs;
    long lastCountCheckMs;
    int lastDescriptionCount = -1;

    public override bool Initialise()
    {
        Name = "ExileMapsLite";
        GameController.PluginBridge.SaveMethod("ExileMapsLite.NodeScreenPos", (Func<Vector2i, Vector2?>)NodeScreenPos);
        return true;
    }

    public override void AreaChange(AreaInstance area) => resetCaches = true;

    AtlasPanel Atlas => GameController?.Game?.IngameState?.IngameUi?.WorldMap?.AtlasPanel;

    public override void Tick()
    {
        var atlas = Atlas;
        if (atlas is not { IsVisible: true })
        {
            lastRefreshMs = 0;
            return;
        }

        if (refreshing)
            return;

        if (resetCaches)
        {
            curves.Clear();
            iconBoxCache.Clear();
            names.Clear();
            curveReadNodeCount = 0;
            lastDescriptionCount = -1;
            lastRefreshMs = 0;
            graph = AtlasGraph.Empty;
            resetCaches = false;
        }

        long now = Environment.TickCount64;
        bool due = now - lastRefreshMs >= Settings.RefreshMs.Value;
        if (!due && now - lastCountCheckMs >= CountCheckMs)
        {
            lastCountCheckMs = now;
            due = atlas.Descriptions.Count != lastDescriptionCount;
        }
        if (!due)
            return;

        refreshing = true;
        lastRefreshMs = now;
        Task.Run(() =>
        {
            try { graph = Build(atlas); }
            catch (Exception e) { LogError($"ExileMapsLite refresh: {e.Message}"); }
            finally { refreshing = false; }
        });
    }

    #endregion

    #region Snapshot

    readonly Dictionary<(Vector2i, int), Vector4> iconBoxCache = [];
    readonly Dictionary<Vector2i, string> names = [];

    AtlasGraph Build(AtlasPanel atlas)
    {
        var descriptions = atlas.Descriptions;
        lastDescriptionCount = descriptions.Count;

        var nodes = new List<AtlasNode>(descriptions.Count);
        var index = new Dictionary<Vector2i, int>(descriptions.Count);
        var elements = new Dictionary<Vector2i, AtlasPanelNode>(descriptions.Count);
        foreach (var d in descriptions)
        {
            var el = d.Element;
            var pos = d.Description3D?.Position ?? Vector3.Zero;
            if (el == null || pos == Vector3.Zero)
                continue;
            index[d.Coordinate] = nodes.Count;
            elements[d.Coordinate] = el;
            var content = ContentOf(el);
            nodes.Add(new AtlasNode(d.Coordinate, pos, StateOf(el), content, content.Length > 0 ? IconBoxOf(d.Coordinate, content.Length, el) : default, NameOf(d.Coordinate, el)));
        }

        var edges = new List<AtlasEdge>(nodes.Count * 2);
        var seen = new HashSet<(Vector2i, Vector2i)>();
        bool missingCurve = false;
        foreach (var set in atlas.Points)
        {
            if (!index.TryGetValue(set.Source, out int a))
                continue;
            foreach (var target in set.Targets)
            {
                if (target == default || !index.TryGetValue(target, out int b))
                    continue;
                var key = EdgeKey(set.Source, target);
                if (!seen.Add(key))
                    continue;
                curves.TryGetValue(key, out var curve);
                missingCurve |= curve == null;
                edges.Add(key.Item1 == set.Source ? new AtlasEdge(a, b, curve) : new AtlasEdge(b, a, curve));
            }
        }

        if (missingCurve && nodes.Count != curveReadNodeCount)
        {
            if (BuildCurves(atlas, nodes))
                for (int i = 0; i < edges.Count; i++)
                    if (edges[i].Curve == null && curves.TryGetValue(EdgeKey(nodes[edges[i].A].Coord, nodes[edges[i].B].Coord), out var c))
                        edges[i] = edges[i] with { Curve = c };
        }

        return new AtlasGraph([.. nodes], [.. edges], index, ButtonBoxes(atlas, index, elements));
    }

    static Vector4 RelativeToCentre(ExileCore2.Shared.RectangleF node, ExileCore2.Shared.RectangleF r) =>
        new(r.X - (node.X + node.Width / 2), r.Y - (node.Y + node.Height / 2), r.Width, r.Height);

    static NodeState StateOf(AtlasPanelNode el) =>
        el.IsVisited || el.IsCompleted ? NodeState.Visited
        : el.IsUnlocked ? NodeState.Unlocked
        : el.IsVisible ? NodeState.Locked
        : NodeState.Hidden;

    static NodeBox[] ButtonBoxes(AtlasPanel atlas, Dictionary<Vector2i, int> index, Dictionary<Vector2i, AtlasPanelNode> elements)
    {
        var list = new List<NodeBox>();
        foreach (var b in atlas.Buttons)
        {
            if (b is not { IsVisible: true } || !index.TryGetValue(b.Coordinate, out int ni) || !elements.TryGetValue(b.Coordinate, out var el))
                continue;
            var nr = el.GetClientRect();
            var br = b.GetClientRect();
            if (nr.Width <= 0 || br.Width <= 0 || br.Height <= 0)
                continue;
            list.Add(new NodeBox(ni, RelativeToCentre(nr, br)));
        }
        return [.. list];
    }

    Vector4 IconBoxOf(Vector2i coord, int contentCount, AtlasPanelNode el)
    {
        var key = (coord, contentCount);
        if (iconBoxCache.TryGetValue(key, out var cached))
            return cached;
        if (el.ChildCount == 0)
            return default;
        var icons = el.Children[0];
        if (icons is not { IsVisibleLocal: true })
            return default;
        var nr = el.GetClientRect();
        var ir = icons.GetClientRect();
        if (nr.Width <= 0 || ir.Width <= 0 || ir.Height <= 0)
            return default;
        var box = RelativeToCentre(nr, ir);
        iconBoxCache[key] = box;
        return box;
    }

    string NameOf(Vector2i coord, AtlasPanelNode el)
    {
        if (names.TryGetValue(coord, out var name))
            return name;
        name = el.Area?.Name;
        if (!string.IsNullOrEmpty(name))
            names[coord] = name;
        return name;
    }

    static ContentKind[] ContentOf(AtlasPanelNode el) =>
        el.ContentIdentity?.Select(c => c?.Id).Where(id => !string.IsNullOrEmpty(id)).Select(ContentKinds.Of).ToArray() ?? [];

    static (Vector2i, Vector2i) EdgeKey(Vector2i a, Vector2i b) =>
        a.X < b.X || (a.X == b.X && a.Y <= b.Y) ? (a, b) : (b, a);

    #endregion

    #region Native curves

    const int CurveSteps = 24;

    bool curveLayoutWarned;
    int curveReadNodeCount;
    readonly Dictionary<(Vector2i, Vector2i), Vector3[]> curves = [];

    static Vector3 Round(Vector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));

    bool BuildCurves(AtlasPanel atlas, List<AtlasNode> nodes)
    {
        var byPos = new Dictionary<Vector3, Vector2i>(nodes.Count);
        foreach (var n in nodes)
            byPos[Round(n.Pos)] = n.Coord;

        var records = ReadConnectionRecords(atlas.Address);
        if (records == null || records.Count == 0)
            return false;
        curveReadNodeCount = nodes.Count;

        bool added = false;
        foreach (var c in records)
        {
            if (c.Segments < 2 || !byPos.TryGetValue(Round(c.P1), out var ca) || !byPos.TryGetValue(Round(c.P2), out var cb))
                continue;
            var key = EdgeKey(ca, cb);
            if (curves.ContainsKey(key))
                continue;
            var pts = Spline.Sample(c.P0, c.P1, c.P2, c.P3, CurveSteps);
            if (key.Item1 != ca)
                Array.Reverse(pts);
            curves[key] = pts;
            added = true;
        }
        return added;
    }

    List<ConnectionCurve> ReadConnectionRecords(long page)
    {
        var mem = GameController.Memory;
        long embed = mem.Read<WorldMapEndgamePage>(page).ConnectionsOwner + WorldMapConnections.OffsetInOwner;
        var header = mem.Read<WorldMapConnections>(embed);
        if (header.Records == 0 || header.Count <= 0 || header.Count > header.Capacity || header.Count > 100_000)
            return FallbackCurves();

        var raw = MemoryMarshal.Cast<byte, ConnectionRecord>(mem.ReadBytes(header.Records, header.Count * Marshal.SizeOf<ConnectionRecord>()));
        if (raw.Length == 0 || raw[0].BackPtr != embed)
            return FallbackCurves();

        var list = new List<ConnectionCurve>(raw.Length);
        foreach (var r in raw)
            if (r.BackPtr == embed)
                list.Add(new ConnectionCurve(V3(r.P0), V3(r.P1), V3(r.P2), V3(r.P3), r.GameSegments));
        return list;

        List<ConnectionCurve> FallbackCurves()
        {
            if (!curveLayoutWarned)
                LogError("ExileMapsLite: native curve layout does not match ExileMapsLiteOffsets.cs, falling back to AtlasPanel.ConnectionCurves");
            curveLayoutWarned = true;
            return Atlas?.ConnectionCurves;
        }
    }

    static Vector3 V3(Vector4 v) => new(v.X, v.Y, v.Z);

    #endregion
}
