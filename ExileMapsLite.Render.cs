using System.Drawing;
using System.Numerics;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite
{
    const float CullMargin = 64f;

    Vector2[] screen = [];
    readonly Vector2[] polyScratch = new Vector2[CurveSteps + 1];
    Camera.CameraSnapshot frameCamera;

    const int ExcludeScanMs = 250;
    const float QuestCornerPad = 20f;
    const float HudClusterGap = 40f;
    const float HudStatuePad = 80f;
    readonly List<RectangleF> excludes = [];
    readonly List<RectangleF> staticExcludes = [];
    readonly List<RectangleF> edgeExcludes = [];
    readonly List<Element> popups = [];
    long nextExcludeScan;
    const int HoverTipHoldMs = 200;
    RectangleF hoverTipRect;
    long hoverTipSeenMs = long.MinValue / 2;

    static readonly HashSet<string> ExcludeTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "WorldmapTitleBar.dds", "AtlasSearchBg.dds", "MapPinButtonBacking.dds", "MapPinLegendBG.dds", "LegendBg.dds", "MapButtonsBgMiddle.dds",
    };

    static readonly HashSet<string> ExcludeWithChildrenTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "MainBgCollapsed.dds", "WorldMapInfoBg.dds",
    };

    const string QuestPanelTexture = "QuestMapBaseCollapsed.dds";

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
        bool fancy = Settings.Mode.Value == "Graphical";
        RefreshExcludes(win.Width);
        AddIconExcludes(g, bounds);

        if (Settings.Connections.Show)
            DrawEdges(g, cam, bounds, fancy);
        if (Settings.Nodes.Show || Settings.Content.Show)
            DrawNodes(g, bounds, fancy);
    }

    unsafe void DrawEdges(AtlasGraph g, Camera.CameraSnapshot cam, RectangleF bounds, bool fancy)
    {
        var s = Settings.Connections;
        var dl = ImGui.GetBackgroundDrawList();
        int stride = fancy ? 1 : 3;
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

            if (e.Curve == null)
            {
                polyScratch[0] = a;
                polyScratch[1] = b;
                NarrowExcludes(polyScratch, 2);
                if (!EdgeExcluded(a, b))
                    Graphics.DrawLine(a, b, s.Width, color);
                continue;
            }

            int count = 0;
            for (int i = 0; i < e.Curve.Length - 1; i += stride)
                polyScratch[count++] = cam.WorldToScreen(e.Curve[i]);
            polyScratch[count++] = b;
            NarrowExcludes(polyScratch, count);

            uint col = U32(color);
            int start = 0;
            fixed (Vector2* pts = polyScratch)
            {
                for (int i = 0; i < count - 1; i++)
                {
                    if (!EdgeExcluded(polyScratch[i], polyScratch[i + 1]))
                        continue;
                    if (i - start >= 1)
                        dl.AddPolyline(pts + start, i - start + 1, col, s.Width.Value, ImDrawFlags.None);
                    start = i + 1;
                }
                if (count - start >= 2)
                    dl.AddPolyline(pts + start, count - start, col, s.Width.Value, ImDrawFlags.None);
            }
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
            if (!ShowState(n.State) || Excluded(p, r))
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

    void RefreshExcludes(float windowWidth)
    {
        long now = Environment.TickCount64;
        if (now >= nextExcludeScan)
        {
            nextExcludeScan = now + ExcludeScanMs;
            excludes.Clear();
            popups.Clear();
            try
            {
                var ui = GameController.Game.IngameState.IngameUi;
                CollectExcludes(ui.WorldMap, 0, windowWidth);
                AddHudCorner(ui.GameUI?.FlaskPanel?.Parent, windowWidth);
                AddHudCorner(ui.SkillBar?.Parent, windowWidth);
                var gameUi = ui.GameUI;
                if (gameUi?.ChildCount > 0)
                    AddExclude(gameUi.Children[0]);
                foreach (var child in ui.WorldMap.Children)
                    if (child != null && TextureFile(child).Contains("Popup", StringComparison.OrdinalIgnoreCase))
                        popups.Add(child);
            }
            catch (Exception e)
            {
                LogError($"ExileMapsLite excludes: {e.Message}");
            }
            staticExcludes.Clear();
            staticExcludes.AddRange(excludes);
        }

        excludes.Clear();
        excludes.AddRange(staticExcludes);
        foreach (var popup in popups)
        {
            try { AddPopupExclude(popup); }
            catch { }
        }
        try
        {
            var tip = GameController.IngameState.UIHoverElement?.Tooltip;
            if (tip is { IsVisibleLocal: true })
            {
                var r = tip.GetClientRect();
                if (r.Width > 0 && r.Height > 0)
                {
                    hoverTipRect = new RectangleF(r.X, r.Y, r.Width, r.Height);
                    hoverTipSeenMs = now;
                }
            }
        }
        catch { }
        if (now - hoverTipSeenMs < HoverTipHoldMs)
            excludes.Add(hoverTipRect);
    }

    void CollectExcludes(Element parent, int depth, float windowWidth)
    {
        if (parent == null || depth > 2)
            return;
        foreach (var child in parent.Children)
        {
            if (child is not { IsVisibleLocal: true })
                continue;
            var tex = TextureFile(child);
            if (ExcludeTextures.Contains(tex))
                AddExclude(child);
            else if (ExcludeWithChildrenTextures.Contains(tex))
            {
                AddExclude(child);
                foreach (var c in child.Children)
                    if (c is { IsVisibleLocal: true })
                        AddExclude(c);
            }
            else if (tex.Equals(QuestPanelTexture, StringComparison.OrdinalIgnoreCase))
                AddQuestCorner(parent, windowWidth);
            CollectExcludes(child, depth + 1, windowWidth);
        }
    }

    void AddQuestCorner(Element panel, float windowWidth)
    {
        float left = float.MaxValue, bottom = 0;
        foreach (var c in panel.Children)
        {
            if (c is not { IsVisibleLocal: true })
                continue;
            var r = c.GetClientRect();
            if (r.Width <= 0 || r.Width > 300 || r.Y > 120 || r.X >= windowWidth)
                continue;
            left = Math.Min(left, r.X);
            bottom = Math.Max(bottom, r.Y + r.Height);
        }
        if (left < windowWidth)
            excludes.Add(new RectangleF(left - 10, 0, windowWidth - left + 10, bottom + QuestCornerPad));
    }

    void AddPopupExclude(Element popup)
    {
        if (popup is not { IsVisibleLocal: true })
            return;
        var r = popup.GetClientRect();
        var box = new RectangleF(r.X, r.Y, r.Width, r.Height);
        UnionChildren(popup, 0, ref box);
        if (box.Width > 0 && box.Height > 0)
            excludes.Add(box);
    }

    static void UnionChildren(Element el, int depth, ref RectangleF box)
    {
        if (depth > 1)
            return;
        foreach (var c in el.Children)
        {
            if (c is not { IsVisibleLocal: true })
                continue;
            var r = c.GetClientRect();
            if (r.Width > 0 && r.Height > 0)
                box = RectangleF.Union(box, new RectangleF(r.X, r.Y, r.Width, r.Height));
            UnionChildren(c, depth + 1, ref box);
        }
    }

    void AddHudCorner(Element root, float windowWidth)
    {
        if (root is not { IsVisibleLocal: true })
            return;
        var rr = root.GetClientRect();
        float rootArea = rr.Width * rr.Height, bottom = rr.Y + rr.Height;
        bool leftSide = rr.X + rr.Width / 2 < windowWidth / 2;
        var parts = new List<RectangleF>();
        foreach (var c in root.Children)
        {
            if (c is not { IsVisibleLocal: true })
                continue;
            var r = c.GetClientRect();
            if (r.Width <= 0 || r.Height <= 0 || r.Width * r.Height >= rootArea * 0.5f)
                continue;
            if (r.Width > 200 && MathF.Abs(r.Width - r.Height) < 2)
            {
                float left = leftSide ? 0 : r.X, right = leftSide ? r.X + r.Width : windowWidth;
                excludes.Add(new RectangleF(left, r.Y, right - left, bottom - r.Y));
                continue;
            }
            parts.Add(new RectangleF(r.X, r.Y, r.Width, r.Height));
        }
        if (parts.Count == 0)
            return;

        parts.Sort((a, b) => a.X.CompareTo(b.X));
        var clusters = new List<RectangleF>();
        var cur = parts[0];
        for (int i = 1; i < parts.Count; i++)
        {
            if (parts[i].X <= cur.Right + HudClusterGap)
                cur = RectangleF.Union(cur, parts[i]);
            else
            {
                clusters.Add(cur);
                cur = parts[i];
            }
        }
        clusters.Add(cur);

        int main = 0;
        for (int i = 1; i < clusters.Count; i++)
            if (clusters[i].Width > clusters[main].Width)
                main = i;
        for (int i = 0; i < clusters.Count; i++)
        {
            var c = clusters[i];
            float x0 = c.X, x1 = c.Right;
            if (i == main)
            {
                if (leftSide) x1 += HudStatuePad;
                else x0 -= HudStatuePad;
            }
            excludes.Add(new RectangleF(x0, c.Y, x1 - x0, bottom - c.Y));
        }
    }

    void AddExclude(Element el)
    {
        if (el is not { IsVisibleLocal: true })
            return;
        var r = el.GetClientRect();
        if (r.Width > 0 && r.Height > 0 && r.X + r.Width > 0)
            excludes.Add(new RectangleF(r.X, r.Y, r.Width, r.Height));
    }

    static string TextureFile(Element el)
    {
        var raw = el.TextureNameRaw;
        if (string.IsNullOrEmpty(raw))
            return "";
        int bar = raw.IndexOf('|');
        if (bar >= 0)
            raw = raw[..bar];
        return raw[(raw.LastIndexOf('/') + 1)..];
    }

    bool Excluded(Vector2 p, float radius)
    {
        foreach (var r in excludes)
            if (p.X + radius > r.Left && p.X - radius < r.Right && p.Y + radius > r.Top && p.Y - radius < r.Bottom)
                return true;
        return false;
    }

    void AddIconExcludes(AtlasGraph g, RectangleF bounds)
    {
        for (int i = 0; i < g.Nodes.Length; i++)
        {
            var box = g.Nodes[i].IconBox;
            if (box.Z <= 0 || g.Nodes[i].State == NodeState.Hidden)
                continue;
            var p = screen[i];
            if (bounds.Contains(p.X, p.Y))
                excludes.Add(new RectangleF(p.X + box.X, p.Y + box.Y, box.Z, box.W));
        }
        foreach (var nb in g.Buttons)
        {
            var p = screen[nb.Node];
            if (bounds.Contains(p.X, p.Y))
                excludes.Add(new RectangleF(p.X + nb.Box.X, p.Y + nb.Box.Y, nb.Box.Z, nb.Box.W));
        }
    }

    void NarrowExcludes(Vector2[] pts, int count)
    {
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = 0; i < count; i++)
        {
            x0 = Math.Min(x0, pts[i].X); x1 = Math.Max(x1, pts[i].X);
            y0 = Math.Min(y0, pts[i].Y); y1 = Math.Max(y1, pts[i].Y);
        }
        edgeExcludes.Clear();
        foreach (var r in excludes)
            if (r.Right >= x0 && r.Left <= x1 && r.Bottom >= y0 && r.Top <= y1)
                edgeExcludes.Add(r);
    }

    bool EdgeExcluded(Vector2 a, Vector2 b)
    {
        foreach (var r in edgeExcludes)
            if (SegmentHitsRect(a, b, r))
                return true;
        return false;
    }

    bool Excluded(Vector2 a, Vector2 b)
    {
        foreach (var r in excludes)
            if (SegmentHitsRect(a, b, r))
                return true;
        return false;
    }

    static bool SegmentHitsRect(Vector2 a, Vector2 b, RectangleF r)
    {
        if (Math.Max(a.X, b.X) < r.Left || Math.Min(a.X, b.X) > r.Right || Math.Max(a.Y, b.Y) < r.Top || Math.Min(a.Y, b.Y) > r.Bottom)
            return false;
        if (r.Contains(a.X, a.Y) || r.Contains(b.X, b.Y))
            return true;
        float t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
        return Clip(-dx, a.X - r.Left) && Clip(dx, r.Right - a.X) && Clip(-dy, a.Y - r.Top) && Clip(dy, r.Bottom - a.Y);

        bool Clip(float p, float q)
        {
            if (p == 0)
                return q >= 0;
            float t = q / p;
            if (p < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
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
