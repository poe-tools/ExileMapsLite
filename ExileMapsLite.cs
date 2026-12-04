using System.Numerics;
using System.Runtime.InteropServices;
using ExileCore2;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite : BaseSettingsPlugin<ExileMapsLiteSettings>
{
    const int CurveSteps = 24;

    volatile AtlasGraph graph = AtlasGraph.Empty;
    volatile bool refreshing;
    long lastRefreshMs;
    int lastDescriptionCount = -1;
    bool curveLayoutWarned;

    readonly Dictionary<(Vector2i, Vector2i), Vector3[]> curves = [];
    readonly Dictionary<Vector2i, string[]> contentByCoord = [];
    readonly Dictionary<Vector2i, Vector4> iconBoxByCoord = [];

    public override bool Initialise()
    {
        Name = "ExileMapsLite";
        GameController.PluginBridge.SaveMethod("ExileMapsLite.NodeScreenPos", (Func<Vector2i, Vector2?>)NodeScreenPos);
        return true;
    }

    AtlasPanel Atlas => GameController?.Game?.IngameState?.IngameUi?.WorldMap?.AtlasPanel;

    public override void Tick()
    {
        var atlas = Atlas;
        if (atlas is not { IsVisible: true })
        {
            lastDescriptionCount = -1;
            return;
        }

        long now = Environment.TickCount64;
        bool due = now - lastRefreshMs >= Settings.RefreshMs.Value || atlas.Descriptions.Count != lastDescriptionCount;
        if (!due || refreshing)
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
            var content = ContentOf(d.Coordinate, el);
            nodes.Add(new AtlasNode(d.Coordinate, pos, StateOf(el), content, content.Length > 0 ? IconBoxOf(d.Coordinate, el) : default));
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
                edges.Add(new AtlasEdge(index[key.Item1], index[key.Item2], curve));
            }
        }

        if (missingCurve && BuildCurves(atlas, nodes))
            for (int i = 0; i < edges.Count; i++)
                if (edges[i].Curve == null && curves.TryGetValue(EdgeKey(nodes[edges[i].A].Coord, nodes[edges[i].B].Coord), out var c))
                    edges[i] = edges[i] with { Curve = c };

        return new AtlasGraph([.. nodes], [.. edges], index, ButtonBoxes(atlas, index, elements));
    }

    bool BuildCurves(AtlasPanel atlas, List<AtlasNode> nodes)
    {
        var byPos = new Dictionary<Vector3, Vector2i>(nodes.Count);
        foreach (var n in nodes)
            byPos[Round(n.Pos)] = n.Coord;

        var records = ReadConnectionRecords(atlas.Address);
        if (records == null)
            return false;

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
        long embed = mem.Read<WorldMapEndgamePage>(page).Owner + WorldMapOwner.Connections;
        var header = mem.Read<WorldMapConnections>(embed);
        if (header.Records == 0 || header.Count <= 0 || header.Count > header.Capacity || header.Count > 100_000)
            return FallbackCurves();

        var raw = MemoryMarshal.Cast<byte, ConnectionRecord>(mem.ReadBytes(header.Records, header.Count * Marshal.SizeOf<ConnectionRecord>()));
        if (raw.Length == 0 || raw[0].Connections != embed)
            return FallbackCurves();

        var list = new List<ConnectionCurve>(raw.Length);
        foreach (var r in raw)
            if (r.Connections == embed)
                list.Add(new ConnectionCurve(V3(r.P0), V3(r.P1), V3(r.P2), V3(r.P3), r.Segments));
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
            list.Add(new NodeBox(ni, new Vector4(br.X - (nr.X + nr.Width / 2), br.Y - (nr.Y + nr.Height / 2), br.Width, br.Height)));
        }
        return [.. list];
    }

    Vector4 IconBoxOf(Vector2i coord, AtlasPanelNode el)
    {
        if (iconBoxByCoord.TryGetValue(coord, out var cached))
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
        var box = new Vector4(ir.X - (nr.X + nr.Width / 2), ir.Y - (nr.Y + nr.Height / 2), ir.Width, ir.Height);
        iconBoxByCoord[coord] = box;
        return box;
    }

    string[] ContentOf(Vector2i coord, AtlasPanelNode el)
    {
        if (contentByCoord.TryGetValue(coord, out var cached))
            return cached;
        var ids = el.ContentIdentity?.Select(c => c?.Id).Where(id => !string.IsNullOrEmpty(id)).ToArray() ?? [];
        contentByCoord[coord] = ids;
        return ids;
    }

    static (Vector2i, Vector2i) EdgeKey(Vector2i a, Vector2i b) =>
        a.X < b.X || (a.X == b.X && a.Y <= b.Y) ? (a, b) : (b, a);

    static Vector3 Round(Vector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));
}
