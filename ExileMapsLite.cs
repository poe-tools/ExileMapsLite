using System.Drawing;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;
using ImGuiNET;

namespace ExileMapsLite;

public class ExileMapsLite : BaseSettingsPlugin<ExileMapsLiteSettings>
{
    const int CurveSteps = 24;
    const float CullMargin = 64f;

    volatile AtlasGraph graph = AtlasGraph.Empty;
    volatile bool refreshing;
    long lastRefreshMs;
    int lastDescriptionCount = -1;

    readonly Dictionary<(Vector2i, Vector2i), Vector3[]> curves = [];
    readonly Dictionary<Vector2i, string[]> contentByCoord = [];

    Vector2[] screen = [];
    readonly Vector2[] polyScratch = new Vector2[CurveSteps + 1];
    Camera.CameraSnapshot frameCamera;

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
        foreach (var d in descriptions)
        {
            var el = d.Element;
            var pos = d.Description3D?.Position ?? Vector3.Zero;
            if (el == null || pos == Vector3.Zero)
                continue;
            index[d.Coordinate] = nodes.Count;
            nodes.Add(new AtlasNode(d.Coordinate, pos, StateOf(el), ContentOf(d.Coordinate, el)));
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

        return new AtlasGraph([.. nodes], [.. edges], index);
    }

    bool BuildCurves(AtlasPanel atlas, List<AtlasNode> nodes)
    {
        var byPos = new Dictionary<Vector3, Vector2i>(nodes.Count);
        foreach (var n in nodes)
            byPos[Round(n.Pos)] = n.Coord;

        bool added = false;
        foreach (var c in atlas.ConnectionCurves)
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

    static NodeState StateOf(AtlasPanelNode el) =>
        el.IsVisited || el.IsCompleted ? NodeState.Visited
        : el.IsUnlocked ? NodeState.Unlocked
        : el.IsVisible ? NodeState.Locked
        : NodeState.Hidden;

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

    Vector2? NodeScreenPos(Vector2i coord)
    {
        var cam = frameCamera;
        var g = graph;
        return cam != null && g.Index.TryGetValue(coord, out int i) ? cam.WorldToScreen(g.Nodes[i].Pos) : null;
    }

    public override void Render()
    {
        frameCamera = null;
        var atlas = Atlas;
        if (atlas is not { IsVisible: true })
            return;

        var g = graph;
        var cam = atlas.Camera?.Snapshot;
        if (cam == null || g.Nodes.Length == 0)
            return;
        frameCamera = cam;

        if (screen.Length < g.Nodes.Length)
            screen = new Vector2[g.Nodes.Length];
        for (int i = 0; i < g.Nodes.Length; i++)
            screen[i] = cam.WorldToScreen(g.Nodes[i].Pos);

        var win = GameController.Window.GetWindowRectangle();
        var bounds = new RectangleF(-CullMargin, -CullMargin, win.Width + CullMargin * 2, win.Height + CullMargin * 2);
        bool fancy = Settings.Graphical;

        if (Settings.Connections.Show)
            DrawEdges(g, cam, bounds, fancy);
        if (Settings.Nodes.Show || Settings.Content.Show)
            DrawNodes(g, bounds, fancy);
    }

    void DrawEdges(AtlasGraph g, Camera.CameraSnapshot cam, RectangleF bounds, bool fancy)
    {
        var s = Settings.Connections;
        var dl = fancy ? ImGui.GetBackgroundDrawList() : default;
        foreach (var e in g.Edges)
        {
            Vector2 a = screen[e.A], b = screen[e.B];
            if (!bounds.Contains(a.X, a.Y) && !bounds.Contains(b.X, b.Y))
                continue;
            var state = (NodeState)Math.Max((byte)g.Nodes[e.A].State, (byte)g.Nodes[e.B].State);
            if (!ShowState(state))
                continue;
            Color color = state switch
            {
                NodeState.Visited => s.VisitedColor,
                NodeState.Unlocked => s.UnlockedColor,
                NodeState.Locked => s.LockedColor,
                _ => s.HiddenColor,
            };

            if (!fancy || e.Curve == null)
            {
                Graphics.DrawLine(a, b, s.Width, color);
                continue;
            }

            for (int i = 0; i < e.Curve.Length; i++)
                polyScratch[i] = cam.WorldToScreen(e.Curve[i]);
            dl.AddPolyline(ref polyScratch[0], e.Curve.Length, U32(color), ImDrawFlags.None, s.Width);
        }
    }

    void DrawNodes(AtlasGraph g, RectangleF bounds, bool fancy)
    {
        var ns = Settings.Nodes;
        var cs = Settings.Content;
        float r = ns.Radius;
        int segments = fancy ? 16 : 8;

        for (int i = 0; i < g.Nodes.Length; i++)
        {
            var p = screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            var n = g.Nodes[i];
            if (!ShowState(n.State))
                continue;

            if (ns.Show)
            {
                Color color = n.State switch
                {
                    NodeState.Visited => ns.VisitedColor,
                    NodeState.Unlocked => ns.UnlockedColor,
                    NodeState.Locked => ns.LockedColor,
                    _ => ns.HiddenColor,
                };
                Graphics.DrawCircleFilled(p, r, color, segments);
                if (fancy)
                    Graphics.DrawCircle(p, r, ns.OutlineColor, 1.5f, segments);
            }

            if (!cs.Show || n.Content.Length == 0)
                continue;
            float pip = cs.PipRadius;
            float x = p.X - (n.Content.Length - 1) * pip * 1.25f;
            for (int c = 0; c < n.Content.Length; c++, x += pip * 2.5f)
            {
                var at = new Vector2(x, p.Y - r - pip - 2f);
                Graphics.DrawCircleFilled(at, pip, ContentColor(n.Content[c]), fancy ? 10 : 6);
                if (fancy)
                    Graphics.DrawCircle(at, pip, ns.OutlineColor, 1f, 10);
            }
        }
    }

    bool ShowState(NodeState state) => state switch
    {
        NodeState.Visited => Settings.Nodes.ShowVisited,
        NodeState.Unlocked => Settings.Nodes.ShowUnlocked,
        NodeState.Locked => Settings.Nodes.ShowLocked,
        _ => Settings.Nodes.ShowHidden,
    };

    Color ContentColor(string id)
    {
        var c = Settings.Content;
        if (id.Contains("Boss", StringComparison.OrdinalIgnoreCase)) return c.Boss;
        if (id.Contains("Breach", StringComparison.OrdinalIgnoreCase)) return c.Breach;
        if (id.Contains("Delirium", StringComparison.OrdinalIgnoreCase)) return c.Delirium;
        if (id.Contains("Expedition", StringComparison.OrdinalIgnoreCase)) return c.Expedition;
        if (id.Contains("Ritual", StringComparison.OrdinalIgnoreCase)) return c.Ritual;
        if (id.Contains("Abyss", StringComparison.OrdinalIgnoreCase)) return c.Abyss;
        return c.Other;
    }

    static uint U32(Color c) => (uint)(c.A << 24 | c.B << 16 | c.G << 8 | c.R);
}
