using System.Drawing;
using System.Numerics;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite
{
    #region Frame

    const float CullMargin = 64f;
    Vector2[] screen = [];
    Camera.CameraSnapshot frameCamera;

    Vector2? NodeScreenPos(Vector2i coord)
    {
        var cam = frameCamera;
        var g = graph;
        return Settings.Enable && cam != null && g.Index.TryGetValue(coord, out int i) ? cam.WorldToScreen(g.Nodes[i].Pos) : null;
    }

    public override void Render()
    {
        frameCamera = null;
        var atlas = Atlas;
        if (atlas is not { IsVisible: true })
        {
            nextExcludeScan = 0;
            return;
        }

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
        bool fancy = Settings.Graphical.Value;
        RefreshExcludes(win.Width, atlas.Address);
        AddIconExcludes(g, bounds);

        if (Settings.Connections.Show)
            DrawEdges(g, cam, bounds, fancy);
        if (Settings.Nodes.Show || Settings.Content.Show)
            DrawNodes(g, bounds, fancy);
        if (Settings.Names.Show)
            DrawNames(g, bounds, fancy);
    }

    #endregion

    #region Draw

    const int CurveStrideFast = 3;
    const int NodeSegmentsFast = 8;
    const int NodeSegmentsFancy = 16;
    const int PipSegmentsFast = 6;
    const int PipSegmentsFancy = 10;
    const float NodeOutlineWidth = 1.5f;
    const float PipOutlineWidth = 1f;
    readonly Vector2[] polyScratch = new Vector2[CurveSteps + 1];

    unsafe void DrawEdges(AtlasGraph g, Camera.CameraSnapshot cam, RectangleF bounds, bool fancy)
    {
        var s = Settings.Connections;
        var dl = ImGui.GetBackgroundDrawList();
        int stride = fancy ? 1 : CurveStrideFast;
        foreach (var e in g.Edges)
        {
            Vector2 a = screen[e.A], b = screen[e.B];
            if (!SegmentHitsRect(a, b, bounds))
                continue;
            var state = (NodeState)Math.Max((byte)g.Nodes[e.A].State, (byte)g.Nodes[e.B].State);
            if (!ShowState(state))
                continue;
            Color color = ByState<Color>(state, s.HiddenColor, s.LockedColor, s.UnlockedColor, s.VisitedColor);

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

            uint col = color.ToImgui();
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
        int segments = fancy ? NodeSegmentsFancy : NodeSegmentsFast;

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
                Color color = ByState<Color>(n.State, ns.HiddenColor, ns.LockedColor, ns.UnlockedColor, ns.VisitedColor);
                Graphics.DrawCircleFilled(p, r, color, segments);
                if (fancy)
                    Graphics.DrawCircle(p, r, ns.OutlineColor, NodeOutlineWidth, segments);
            }

            if (!cs.Show || n.Content.Length == 0)
                continue;
            float pip = cs.PipRadius;
            float x = p.X - (n.Content.Length - 1) * pip * 1.25f;
            for (int c = 0; c < n.Content.Length; c++, x += pip * 2.5f)
            {
                var at = new Vector2(x, p.Y - r - pip - 2f);
                Graphics.DrawCircleFilled(at, pip, cs.ColorOf(n.Content[c]), fancy ? PipSegmentsFancy : PipSegmentsFast);
                if (fancy)
                    Graphics.DrawCircle(at, pip, ns.OutlineColor, PipOutlineWidth, PipSegmentsFancy);
            }
        }
    }

    static readonly Vector2[] OutlineCorners = [new(-1, -1), new(1, -1), new(-1, 1), new(1, 1)];
    static readonly Vector2[] OutlineRing = [new(-1, -1), new(0, -1), new(1, -1), new(-1, 0), new(1, 0), new(-1, 1), new(0, 1), new(1, 1)];
    const float OutlineRingPerPx = 0.055f;
    static readonly Vector2 NameBoxPad = new(5f, 2f);

    readonly Dictionary<string, Vector2> nameSizes = [];
    float nameSizesFor;

    unsafe void DrawNames(AtlasGraph g, RectangleF bounds, bool fancy)
    {
        var s = Settings.Names;
        var dl = ImGui.GetBackgroundDrawList();
        var font = ImGui.GetFont();
        float size = ImGui.GetFontSize() * s.Scale;
        if (size != nameSizesFor)
        {
            nameSizes.Clear();
            nameSizesFor = size;
        }
        float top = (Settings.Nodes.Show ? Settings.Nodes.Radius : 0f) + s.Offset;
        uint col = s.Color.Value.ToImgui();
        uint outline = s.OutlineColor.Value.ToImgui();
        var offsets = fancy ? OutlineRing : OutlineCorners;
        float px = fancy ? MathF.Max(1f, size * OutlineRingPerPx) : 1f;
        bool boxed = s.Background || s.Border;
        var pad = boxed ? NameBoxPad + new Vector2(s.Border ? s.BorderThickness : 0f) : new Vector2(s.Outline ? px : 0f);
        uint bg = s.BackgroundColor.Value.ToImgui();
        uint border = s.BorderColor.Value.ToImgui();
        float rounding = s.Rounding;

        for (int i = 0; i < g.Nodes.Length; i++)
        {
            var p = screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            var n = g.Nodes[i];
            if (string.IsNullOrEmpty(n.Name) || !ShowState(n.State) || (n.State == NodeState.Hidden && !s.ShowHidden))
                continue;
            if (!nameSizes.TryGetValue(n.Name, out var ts))
                nameSizes[n.Name] = ts = font.CalcTextSizeA(size, float.MaxValue, 0f, n.Name);
            var pos = new Vector2(MathF.Round(p.X - ts.X / 2), MathF.Round(p.Y + top + pad.Y));
            Vector2 min = pos - pad, max = pos + ts + pad;
            if (Excluded(min.X, min.Y, max.X, max.Y))
                continue;
            if (s.Background)
                dl.AddRectFilled(min, max, bg, rounding);
            if (s.Border)
                dl.AddRect(min, max, border, rounding, s.BorderThickness.Value, ImDrawFlags.None);
            if (s.Outline)
                foreach (var o in offsets)
                    dl.AddText(font, size, pos + o * px, outline, n.Name);
            dl.AddText(font, size, pos, col, n.Name);
        }
    }

    bool ShowState(NodeState state)
    {
        var n = Settings.Nodes;
        return ByState<bool>(state, n.ShowHidden, n.ShowLocked, n.ShowUnlocked, n.ShowVisited);
    }

    static T ByState<T>(NodeState state, T hidden, T locked, T unlocked, T visited) => state switch
    {
        NodeState.Visited => visited,
        NodeState.Unlocked => unlocked,
        NodeState.Locked => locked,
        _ => hidden,
    };

    #endregion

    #region Exclusion zones

    const int ExcludeScanMs = 250;
    const int ExcludeErrorLogMs = 5000;
    const int HoverTipHoldMs = 200;
    const float QuestCornerPad = 20f;
    const float HudClusterGap = 40f;
    const float HudStatuePad = 80f;
    const string QuestPanelTexture = "QuestMapBaseCollapsed.dds";

    readonly List<RectangleF> excludes = [];
    readonly List<RectangleF> staticExcludes = [];
    readonly List<RectangleF> edgeExcludes = [];
    readonly List<Element> popups = [];
    long nextExcludeScan;
    long nextExcludeErrorMs;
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

    void RefreshExcludes(float windowWidth, long atlasAddress)
    {
        long now = Environment.TickCount64;
        if (now >= nextExcludeScan)
        {
            nextExcludeScan = now + ExcludeScanMs;
            try
            {
                excludes.Clear();
                popups.Clear();
                var ui = GameController.Game.IngameState.IngameUi;
                CollectExcludes(ui.WorldMap, 0, windowWidth, atlasAddress);
                AddHudCorner(ui.GameUI?.FlaskPanel?.Parent, windowWidth);
                AddHudCorner(ui.SkillBar?.Parent, windowWidth);
                var gameUi = ui.GameUI;
                if (gameUi?.ChildCount > 0)
                    AddExclude(gameUi.Children[0]);
                foreach (var child in ui.WorldMap.Children)
                    if (child != null && TextureFile(child).Contains("Popup", StringComparison.OrdinalIgnoreCase))
                        popups.Add(child);
                staticExcludes.Clear();
                staticExcludes.AddRange(excludes);
            }
            catch (Exception e)
            {
                LogExcludeError(e, now);
            }
        }

        excludes.Clear();
        excludes.AddRange(staticExcludes);
        try
        {
            var tip = GameController.IngameState.UIHoverElement?.Tooltip;
            if (tip is { IsVisibleLocal: true } && TryRect(tip, out var r))
            {
                hoverTipRect = r;
                hoverTipSeenMs = now;
            }
            foreach (var popup in popups)
                AddPopupExclude(popup);
        }
        catch (Exception e)
        {
            LogExcludeError(e, now);
        }
        if (now - hoverTipSeenMs < HoverTipHoldMs)
            excludes.Add(hoverTipRect);
    }

    void LogExcludeError(Exception e, long now)
    {
        if (now < nextExcludeErrorMs)
            return;
        nextExcludeErrorMs = now + ExcludeErrorLogMs;
        LogError($"ExileMapsLite excludes: {e.Message}");
    }

    void CollectExcludes(Element parent, int depth, float windowWidth, long skip)
    {
        if (parent == null || depth > 2)
            return;
        foreach (var child in parent.Children)
        {
            if (child?.Address == skip)
                continue;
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
            CollectExcludes(child, depth + 1, windowWidth, skip);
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
        var pr = popup.GetClientRect();
        var box = new RectangleF(pr.X, pr.Y, pr.Width, pr.Height);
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
            if (TryRect(c, out var r))
                box = RectangleF.Union(box, r);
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
            if (!TryRect(c, out var r) || r.Width * r.Height >= rootArea * 0.5f)
                continue;
            if (r.Width > 200 && MathF.Abs(r.Width - r.Height) < 2)
            {
                float left = leftSide ? 0 : r.X, right = leftSide ? r.X + r.Width : windowWidth;
                excludes.Add(new RectangleF(left, r.Y, right - left, bottom - r.Y));
                continue;
            }
            parts.Add(r);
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
        if (TryRect(el, out var r) && r.X + r.Width > 0)
            excludes.Add(r);
    }

    static bool TryRect(Element el, out RectangleF rect)
    {
        var r = el.GetClientRect();
        rect = new RectangleF(r.X, r.Y, r.Width, r.Height);
        return r.Width > 0 && r.Height > 0;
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

    bool Excluded(Vector2 p, float radius) => Excluded(p.X - radius, p.Y - radius, p.X + radius, p.Y + radius);

    bool Excluded(float x0, float y0, float x1, float y1)
    {
        foreach (var r in excludes)
            if (x1 > r.Left && x0 < r.Right && y1 > r.Top && y0 < r.Bottom)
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

    #endregion
}
