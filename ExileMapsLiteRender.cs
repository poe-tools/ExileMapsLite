using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Text;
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
    Vector2 lastWindowSize;
    Camera.CameraSnapshot frameCamera;

    static bool Drawable(byte flags) => (flags & NodeFlag.HasPos) != 0 && (flags & (NodeFlag.Dead | NodeFlag.Ghost)) == 0;

    static NodeState StateAt(DynAtlas dy, int i) => i < dy.Count ? (NodeState)dy.State[i] : NodeState.Hidden;

    internal Vector2? NodeScreenPos(Vector2i coord)
    {
        var cam = frameCamera;
        var st = cache.Static;
        return Settings.Enable && cam != null && st.Index.TryGetValue(coord, out int i) && i < st.Count && (st.Flags[i] & NodeFlag.HasPos) != 0
            ? cam.WorldToScreen(st.Pos[i])
            : null;
    }

    internal float? IconTop(Vector2i coord)
    {
        var cam = frameCamera;
        var st = cache.Static;
        var boxes = extras.IconBox;
        return Settings.Enable && cam != null && st.Index.TryGetValue(coord, out int i) && i < st.Count && Drawable(st.Flags[i]) && i < boxes.Length && boxes[i].Z > 0 && StateAt(cache.Dyn, i) != NodeState.Hidden
            ? cam.WorldToScreen(st.Pos[i]).Y + boxes[i].Y
            : null;
    }

    readonly StyleResolver styleResolver = new();
    long styleVersion = -1;
    int styleRevision = -1;

    void EnsureStyles(StaticAtlas st, DynAtlas dy)
    {
        long version = cache.Version;
        int revision = Settings.Customization.Revision;
        if (version == styleVersion && revision == styleRevision)
            return;
        long t = Stopwatch.GetTimestamp();
        styleResolver.Rebuild(Settings.Customization, st, dy);
        styleVersion = version;
        styleRevision = revision;
        AtlasPerf.Record("style", Stopwatch.GetTimestamp() - t);
    }

    long perfNodesVersion = -1;
    string perfNodes = "";

    void DrawPerf()
    {
        long version = cache.Version;
        if (version != perfNodesVersion)
        {
            var st = cache.Static;
            var dy = cache.Dyn;
            int ghost = 0, dead = 0, disk = 0;
            for (int i = 0; i < st.Count; i++)
            {
                if ((st.Flags[i] & NodeFlag.Dead) != 0)
                    dead++;
                else if ((st.Flags[i] & NodeFlag.Ghost) != 0)
                    ghost++;
                if (i < dy.Count && (dy.Flags[i] & NodeFlag.FromDisk) != 0)
                    disk++;
            }
            perfNodes = $"nodes: {st.Count} (ghost {ghost}, dead {dead}, from disk {disk})";
            perfNodesVersion = version;
        }

        ImGui.Begin("ExileMapsLite perf");
        ImGui.TextUnformatted(perfNodes);
        AtlasPerf.Draw();
        ImGui.TextUnformatted($"GC gen0: {GC.CollectionCount(0)}");
        ImGui.TextUnformatted($"alloc bytes: {GC.GetAllocatedBytesForCurrentThread()}");
        ImGui.End();
    }

    public override void Render()
    {
        long t = Stopwatch.GetTimestamp();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        RenderAtlas();
        AtlasPerf.Record("render", Stopwatch.GetTimestamp() - t);
        AtlasPerf.Record("render alloc", GC.GetAllocatedBytesForCurrentThread() - bytes);
        if (Settings.Cache.ShowPerf)
            DrawPerf();
    }

    void RenderAtlas()
    {
        frameCamera = null;
        var atlas = Atlas;
        if (atlas is not { IsVisible: true })
        {
            nextExcludeScan = 0;
            nextHoverPoll = 0;
            popupExcludes.Clear();
            textureNames.Clear();
            return;
        }

        EnsureCatalogue();
        var st = cache.Static;
        var dy = cache.Dyn;
        var cam = atlas.Camera?.Snapshot;
        if (cam == null || st.Count == 0)
            return;
        frameCamera = cam;
        EnsureStyles(st, dy);
        if (Settings.Modifiers.Show)
            EnsureModLines(st, dy);

        if (screen.Length < st.Count)
            screen = new Vector2[st.Count];
        for (int i = 0; i < st.Count; i++)
            screen[i] = cam.WorldToScreen(st.Pos[i]);

        var win = GameController.Window.GetWindowRectangle();
        if (win.Width > 0 && win.Height > 0)
            lastWindowSize = new Vector2(win.Width, win.Height);
        var size = lastWindowSize;
        if (!(size.X > 0 && size.Y > 0))
        {
            var display = ImGui.GetIO().DisplaySize;
            size = display.X > 0 && display.Y > 0 ? display : Vector2.Zero;
        }
        bool sized = size.X > 0 && size.Y > 0;
        var bounds = sized
            ? new RectangleF(-CullMargin, -CullMargin, size.X + CullMargin * 2, size.Y + CullMargin * 2)
            : new RectangleF(-1e6f, -1e6f, 2e6f, 2e6f);
        bool fancy = Settings.Graphical.Value;
        renderFancy = fancy;
        RefreshExcludes(size.X, atlas.Address);
        uiExcludeCount = excludes.Count;
        AddIconExcludes(st, dy, extras, bounds);

        if (Settings.Connections.Show)
            DrawEdges(st, dy, cam, bounds, fancy);
        if (Settings.Nodes.Show || Settings.Content.Show)
            DrawNodes(st, dy, bounds, fancy);
        ResetLabels(st.Count);
        if (Settings.Names.Show)
            DrawNames(st, dy, bounds, fancy);
        if (Settings.Modifiers.Show)
            DrawModifiers(st, dy, bounds, fancy);
        RenderModules(st, dy, screen, cam, bounds, size);
    }

    #endregion

    #region Draw

    const int CurveStrideFast = 3;
    const float CurvePxPerSample = 16f;
    const int NodeSegmentsFast = 8;
    const int NodeSegmentsFancy = 16;
    const int PipSegmentsFast = 6;
    const int PipSegmentsFancy = 10;
    const float NodeOutlineWidth = 1.5f;
    const float PipOutlineWidth = 1f;
    readonly Vector2[] polyScratch = new Vector2[CurveSteps + 1];

    unsafe void DrawEdges(StaticAtlas st, DynAtlas dy, Camera.CameraSnapshot cam, RectangleF bounds, bool fancy)
    {
        var s = Settings.Connections;
        var dl = ImGui.GetBackgroundDrawList();
        int strideFloor = fancy ? 1 : CurveStrideFast;
        for (int e = 0; e < st.EdgeCount; e++)
        {
            int ea = st.EdgeA[e], eb = st.EdgeB[e];
            if (!Drawable(st.Flags[ea]) || !Drawable(st.Flags[eb]))
                continue;
            Vector2 a = screen[ea], b = screen[eb];
            if (!SegmentHitsRect(a, b, bounds))
                continue;
            var state = (NodeState)Math.Max((byte)StateAt(dy, ea), (byte)StateAt(dy, eb));
            if (!ShowState(state))
                continue;
            Color color = ByState<Color>(state, s.HiddenColor, s.LockedColor, s.UnlockedColor, s.VisitedColor);

            int offset = st.EdgeCurveOffset[e];
            if (offset < 0 || offset + CurveSteps >= st.CurvePoints.Length)
            {
                polyScratch[0] = a;
                polyScratch[1] = b;
                NarrowExcludes(polyScratch, 2);
                if (!EdgeExcluded(a, b))
                    Graphics.DrawLine(a, b, s.Width, color);
                continue;
            }

            int want = (int)(Vector2.Distance(a, b) / CurvePxPerSample);
            int stride = Math.Max(strideFloor, want <= 0 ? CurveSteps : CurveSteps / want);
            int count = 0;
            for (int i = 0; i < CurveSteps; i += stride)
                polyScratch[count++] = cam.WorldToScreen(st.CurvePoints[offset + i]);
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

    void DrawNodes(StaticAtlas st, DynAtlas dy, RectangleF bounds, bool fancy)
    {
        var ns = Settings.Nodes;
        var cs = Settings.Content;
        float r = ns.Radius;
        int segments = fancy ? NodeSegmentsFancy : NodeSegmentsFast;
        var kinds = ContentNames.KindOfId;
        var styles = styleResolver.Styles;
        int styled = styleResolver.Any ? styleResolver.Count : 0;
        float baseR = r;

        for (int i = 0; i < st.Count; i++)
        {
            if (!Drawable(st.Flags[i]))
                continue;
            var p = screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            var state = StateAt(dy, i);
            var mask = i < styled ? styles[i].Mask : 0;
            r = (mask & StyleField.Radius) != 0 ? styles[i].Radius : baseR;
            bool nodeVis = (mask & StyleField.NodeVis) != 0;
            bool nodeHide = (mask & StyleField.NodeHidden) != 0;
            if (nodeHide || !(nodeVis || ShowState(state)) || Excluded(p, r))
                continue;

            if (ns.Show)
            {
                Color color = (mask & StyleField.NodeColor) != 0
                    ? styles[i].NodeColor
                    : ByState<Color>(state, ns.HiddenColor, ns.LockedColor, ns.UnlockedColor, ns.VisitedColor);
                Graphics.DrawCircleFilled(p, r, color, segments);
                if (fancy)
                    Graphics.DrawCircle(p, r, ns.OutlineColor, NodeOutlineWidth, segments);
            }

            if (!cs.Show || i >= dy.Count)
                continue;
            int c0 = dy.ContentOffset[i], c1 = dy.ContentOffset[i + 1];
            int n = c1 - c0;
            if (n <= 0 || c1 > dy.ContentId.Length)
                continue;
            float pip = cs.PipRadius;
            float x = p.X - (n - 1) * pip * 1.25f;
            for (int c = c0; c < c1; c++, x += pip * 2.5f)
            {
                byte id = dy.ContentId[c];
                var kind = id < kinds.Length ? kinds[id] : ContentKind.Other;
                var at = new Vector2(x, p.Y - r - pip - 2f);
                Graphics.DrawCircleFilled(at, pip, cs.ColorOf(kind), fancy ? PipSegmentsFancy : PipSegmentsFast);
                if (fancy)
                    Graphics.DrawCircle(at, pip, ns.OutlineColor, PipOutlineWidth, PipSegmentsFancy);
            }
        }
    }

    static readonly Vector2[] OutlineCorners = [new(-1, -1), new(1, -1), new(-1, 1), new(1, 1)];
    static readonly Vector2[] OutlineRing = [new(-1, -1), new(0, -1), new(1, -1), new(-1, 0), new(1, 0), new(-1, 1), new(0, 1), new(1, 1)];
    const float OutlineRingPerPx = 0.055f;
    static readonly Vector2 NameBoxPad = new(5f, 2f);

    const int MaxNameSizes = 4096;
    readonly Dictionary<(string, float), Vector2> nameSizes = [];
    readonly Dictionary<string, byte[]> nameUtf8 = [];
    readonly List<RectangleF> placedNames = [];
    float[] nameBottom = [];

    void ResetLabels(int count)
    {
        placedNames.Clear();
        if (nameBottom.Length < count)
            nameBottom = new float[count];
        Array.Fill(nameBottom, float.NaN, 0, count);
    }

    unsafe void DrawNames(StaticAtlas st, DynAtlas dy, RectangleF bounds, bool fancy)
    {
        var s = Settings.Names;
        var dl = ImGui.GetBackgroundDrawList();
        var font = ImGui.GetFont();
        float fontSize = ImGui.GetFontSize();
        if (nameSizes.Count > MaxNameSizes)
            nameSizes.Clear();
        float baseRadius = Settings.Nodes.Show ? Settings.Nodes.Radius : 0f;
        uint baseCol = s.Color.Value.ToImgui();
        uint baseOutline = s.OutlineColor.Value.ToImgui();
        var offsets = fancy ? OutlineRing : OutlineCorners;
        uint baseBg = s.BackgroundColor.Value.ToImgui();
        uint border = s.BorderColor.Value.ToImgui();
        float rounding = s.Rounding;
        var styles = styleResolver.Styles;
        int styled = styleResolver.Any ? styleResolver.Count : 0;
        var nameOverride = nameOverrideField;

        for (int i = 0; i < st.Count; i++)
        {
            string name = st.Name[i];
            if (string.IsNullOrEmpty(name) || !Drawable(st.Flags[i]))
                continue;
            if (nameOverride != null && i < nameOverride.Length && nameOverride[i] != null)
                name = nameOverride[i];
            var p = screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            var state = StateAt(dy, i);
            var mask = i < styled ? styles[i].Mask : 0;
            bool labelVis = (mask & StyleField.LabelVis) != 0;
            if ((mask & StyleField.LabelHidden) != 0 || (!labelVis && (!ShowState(state) || (state == NodeState.Hidden && !s.ShowHidden))))
                continue;
            float scale = (mask & StyleField.TextScale) != 0 ? styles[i].TextScale : s.Scale;
            float size = fontSize * scale;
            float top = (Settings.Nodes.Show ? ((mask & StyleField.Radius) != 0 ? styles[i].Radius : baseRadius) : 0f) + s.Offset;
            uint col = (mask & StyleField.TextColor) != 0 ? styles[i].TextColor : baseCol;
            bool outlineOn = (mask & StyleField.Outline) != 0 ? (mask & StyleField.OutlineOn) != 0 : s.Outline;
            uint outline = (mask & StyleField.Outline) != 0 ? styles[i].OutlineColor : baseOutline;
            bool bgOn = (mask & StyleField.Background) != 0 ? (mask & StyleField.BackgroundOn) != 0 : s.Background;
            uint bg = (mask & StyleField.Background) != 0 ? styles[i].BackgroundColor : baseBg;
            float px = fancy ? MathF.Max(1f, size * OutlineRingPerPx) : 1f;
            bool boxed = bgOn || s.Border;
            var pad = boxed ? NameBoxPad + new Vector2(s.Border ? s.BorderThickness : 0f) : new Vector2(outlineOn ? px : 0f);
            if (!nameSizes.TryGetValue((name, size), out var ts))
                nameSizes[(name, size)] = ts = font.CalcTextSizeA(size, float.MaxValue, 0f, name);
            var pos = new Vector2(MathF.Round(p.X - ts.X / 2), MathF.Round(p.Y + top + pad.Y));
            Vector2 min = pos - pad, max = pos + ts + pad;
            if (Excluded(min.X, min.Y, max.X, max.Y) || PlacedOverlap(min, max))
                continue;
            placedNames.Add(new RectangleF(min.X, min.Y, max.X - min.X, max.Y - min.Y));
            nameBottom[i] = max.Y;
            if (!nameUtf8.TryGetValue(name, out var utf8))
                nameUtf8[name] = utf8 = Encoding.UTF8.GetBytes(name);
            if (bgOn)
                dl.AddRectFilled(min, max, bg, rounding);
            if (s.Border)
                dl.AddRect(min, max, border, rounding, s.BorderThickness.Value, ImDrawFlags.None);
            fixed (byte* text = utf8)
            {
                byte* end = text + utf8.Length;
                if (outlineOn)
                    foreach (var o in offsets)
                        dl.AddText(font, size, pos + o * px, outline, text, end);
                dl.AddText(font, size, pos, col, text, end);
            }
        }
    }

    unsafe void DrawModifiers(StaticAtlas st, DynAtlas dy, RectangleF bounds, bool fancy)
    {
        var m = Settings.Modifiers;
        var ml = modLines;
        var dl = ImGui.GetBackgroundDrawList();
        var font = ImGui.GetFont();
        if (nameSizes.Count > MaxNameSizes)
            nameSizes.Clear();
        float size = fontSizeOf(m.Scale.Value, m.Scale.Min, m.Scale.Max, ImGui.GetFontSize());
        float baseRadius = Settings.Nodes.Show ? Settings.Nodes.Radius : 0f;
        float nameOffset = Settings.Names.Offset;
        float gap = m.LineGap;
        uint showCol = m.ShowColor.Value.ToImgui();
        uint highCol = m.HighlightColor.Value.ToImgui();
        uint outline = m.OutlineColor.Value.ToImgui();
        uint bg = m.BackgroundColor.Value.ToImgui();
        bool outlineOn = m.Outline;
        bool bgOn = m.Background;
        float px = fancy ? MathF.Max(1f, size * OutlineRingPerPx) : 1f;
        var offsets = fancy ? OutlineRing : OutlineCorners;
        var pad = bgOn ? NameBoxPad : new Vector2(outlineOn ? px : 0f);
        int limit = Math.Min(st.Count, ml.Count);

        for (int i = 0; i < limit; i++)
        {
            int l0 = ml.Offset[i], l1 = ml.Offset[i + 1];
            if (l0 == l1 || !Drawable(st.Flags[i]))
                continue;
            var p = screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            if (!ByState<bool>(StateAt(dy, i), m.ShowHidden, m.ShowLocked, m.ShowUnlocked, m.ShowVisited))
                continue;
            float y = float.IsNaN(nameBottom[i]) ? p.Y + baseRadius + nameOffset : nameBottom[i];
            for (int l = l0; l < l1; l++)
            {
                string plain = ml.Plain[l];
                if (!nameSizes.TryGetValue((plain, size), out var ts))
                    nameSizes[(plain, size)] = ts = font.CalcTextSizeA(size, float.MaxValue, 0f, plain);
                y += gap;
                var pos = new Vector2(MathF.Round(p.X - ts.X / 2), MathF.Round(y + pad.Y));
                Vector2 min = pos - pad, max = pos + ts + pad;
                y = max.Y;
                if (Excluded(min.X, min.Y, max.X, max.Y) || PlacedOverlap(min, max))
                    continue;
                placedNames.Add(new RectangleF(min.X, min.Y, max.X - min.X, max.Y - min.Y));
                if (bgOn)
                    dl.AddRectFilled(min, max, bg, Settings.Names.Rounding);
                var utf8 = ml.Text[l];
                fixed (byte* text = utf8)
                {
                    byte* end = text + utf8.Length;
                    if (outlineOn)
                        foreach (var o in offsets)
                            dl.AddText(font, size, pos + o * px, outline, text, end);
                    dl.AddText(font, size, pos, ml.Highlight[l] ? highCol : showCol, text, end);
                }
            }
            nameBottom[i] = y;
        }
    }

    volatile string[] nameOverrideField;
    internal string[] NameOverride { get => nameOverrideField; set => nameOverrideField = value; }
    bool renderFancy;

    internal float LabelBottom(int id) => (uint)id < (uint)nameBottom.Length ? nameBottom[id] : float.NaN;

    internal float LabelFontSize(float scale, float min, float max) => fontSizeOf(scale, min, max, ImGui.GetFontSize());

    internal unsafe float DrawLabelLine(float cx, float y, string plain, byte[] utf8, float size, uint color)
    {
        var m = Settings.Modifiers;
        var dl = ImGui.GetBackgroundDrawList();
        var font = ImGui.GetFont();
        if (nameSizes.Count > MaxNameSizes)
            nameSizes.Clear();
        bool outlineOn = m.Outline;
        bool bgOn = m.Background;
        float px = renderFancy ? MathF.Max(1f, size * OutlineRingPerPx) : 1f;
        var offsets = renderFancy ? OutlineRing : OutlineCorners;
        var pad = bgOn ? NameBoxPad : new Vector2(outlineOn ? px : 0f);
        if (!nameSizes.TryGetValue((plain, size), out var ts))
            nameSizes[(plain, size)] = ts = font.CalcTextSizeA(size, float.MaxValue, 0f, plain);
        y += m.LineGap;
        var pos = new Vector2(MathF.Round(cx - ts.X / 2), MathF.Round(y + pad.Y));
        Vector2 min = pos - pad, max = pos + ts + pad;
        if (Excluded(min.X, min.Y, max.X, max.Y) || PlacedOverlap(min, max))
            return max.Y;
        placedNames.Add(new RectangleF(min.X, min.Y, max.X - min.X, max.Y - min.Y));
        if (bgOn)
            dl.AddRectFilled(min, max, m.BackgroundColor.Value.ToImgui(), Settings.Names.Rounding);
        fixed (byte* text = utf8)
        {
            byte* end = text + utf8.Length;
            if (outlineOn)
            {
                uint outline = m.OutlineColor.Value.ToImgui();
                foreach (var o in offsets)
                    dl.AddText(font, size, pos + o * px, outline, text, end);
            }
            dl.AddText(font, size, pos, color, text, end);
        }
        return max.Y;
    }

    static float fontSizeOf(float scale, float min, float max, float fontSize) =>
        fontSize * Math.Clamp(MathF.Round(scale * 4f) / 4f, min, max);

    internal bool PlacedOverlap(Vector2 min, Vector2 max)
    {
        foreach (var r in placedNames)
            if (max.X > r.Left && min.X < r.Right && max.Y > r.Top && min.Y < r.Bottom)
                return true;
        return false;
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

    #region Exclusions

    const int ExcludeScanMs = 250;
    const int ExcludeErrorLogMs = 5000;
    const int HoverTipHoldMs = 200;
    const int HoverPollMs = 50;
    const float QuestCornerPad = 20f;
    const float HudClusterGap = 40f;
    const float HudStatuePad = 80f;
    const string QuestPanelTexture = "QuestMapBaseCollapsed.dds";
    const string ArmyPanelTexture = "CompositionBg.dds";
    const string PopupFrameTexture = "PopupFrameBgTile1.dds";
    const string DialogTexture = "NPCDialogueStyles.dat";
    const float DialogFramePad = 0.02f;
    const float DialogPlaqueHalfWidth = 0.2f;
    const float DialogPlaqueHeight = 0.11f;
    const float DialogPortraitWidth = 0.32f;
    const float DialogPortraitHeight = 0.34f;

    readonly List<RectangleF> excludes = [];
    int uiExcludeCount;
    readonly List<RectangleF> staticExcludes = [];
    readonly List<RectangleF> edgeExcludes = [];
    sealed class Popup
    {
        public Element El;
        public bool Visible;
        public RectangleF Box;
    }

    readonly List<Popup> popups = [];
    readonly Dictionary<long, string> textureNames = [];
    readonly List<RectangleF> hudParts = [];
    readonly List<RectangleF> hudClusters = [];
    static readonly Comparison<RectangleF> ByLeft = (a, b) => a.X.CompareTo(b.X);
    long nextExcludeScan;
    long nextHoverPoll;
    readonly List<RectangleF> popupExcludes = [];
    long nextExcludeErrorMs;
    RectangleF hoverTipRect;
    long hoverTipSeenMs = long.MinValue / 2;

    static readonly HashSet<string> ExcludeTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "WorldmapTitleBar.dds", "AtlasSearchBg.dds", "MapPinButtonBacking.dds", "MapPinLegendBG.dds", "LegendBg.dds", "MapButtonsBgMiddle.dds", "QuestMapBase.dds", "ResourcesBg.dds",
    };

    static readonly HashSet<string> ExcludeWithChildrenTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "MainBgCollapsed.dds", "MainBgExpanded.dds", "WorldMapInfoBg.dds",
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
                AddExclude(ui.OpenLeftPanel);
                AddExclude(ui.OpenRightPanel);
                AddPopupWindows(ui);
                var gameUi = ui.GameUI;
                if (gameUi?.ChildCount > 0)
                    AddExclude(gameUi.Children[0]);
                foreach (var child in ui.WorldMap.Children)
                    if (child != null && TextureFile(child).Contains("Popup", StringComparison.OrdinalIgnoreCase))
                        popups.Add(new Popup { El = child });
                foreach (var popup in popups)
                    UpdatePopup(popup, popup.El.IsVisibleLocal);
                staticExcludes.Clear();
                staticExcludes.AddRange(excludes);
                nextHoverPoll = 0;
            }
            catch (Exception e)
            {
                LogExcludeError(e, now);
            }
        }

        excludes.Clear();
        excludes.AddRange(staticExcludes);
        if (now >= nextHoverPoll)
        {
            nextHoverPoll = now + HoverPollMs;
            try
            {
                var tip = GameController.IngameState.UIHoverElement?.Tooltip;
                if (tip is { IsVisibleLocal: true })
                {
                    var tr = tip.GetClientRect();
                    var box = new RectangleF(tr.X, tr.Y, tr.Width, tr.Height);
                    UnionChildren(tip, 0, ref box);
                    if (box.Width > 1 && box.Height > 1)
                    {
                        hoverTipRect = box;
                        hoverTipSeenMs = now;
                    }
                }
                popupExcludes.Clear();
                foreach (var popup in popups)
                {
                    bool visible = popup.El.IsVisibleLocal;
                    if (visible != popup.Visible)
                        UpdatePopup(popup, visible);
                    if (visible && popup.Box.Width > 0 && popup.Box.Height > 0)
                        popupExcludes.Add(popup.Box);
                }
            }
            catch (Exception e)
            {
                LogExcludeError(e, now);
            }
        }
        excludes.AddRange(popupExcludes);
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
            else if (tex.Equals(ArmyPanelTexture, StringComparison.OrdinalIgnoreCase))
                AddExclude(parent);
            else if (tex.Equals(PopupFrameTexture, StringComparison.OrdinalIgnoreCase))
                AddWindow(child);
            else if (tex.Equals(DialogTexture, StringComparison.OrdinalIgnoreCase))
                AddDialog(child);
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

    void AddWindow(Element el)
    {
        if (!TryRect(el, out var box))
            return;
        UnionChildren(el, 0, ref box);
        excludes.Add(box);
    }

    void AddPopupWindows(Element ui)
    {
        foreach (var child in ui.Children)
            if (child is { IsVisibleLocal: true, ChildCount: > 0 } && child.Children[0] is { IsVisibleLocal: true } frame && TextureFile(frame).Equals(PopupFrameTexture, StringComparison.OrdinalIgnoreCase))
                AddWindow(frame);
    }

    void AddDialog(Element el)
    {
        if (!TryRect(el, out var r))
            return;
        float w = r.Width, pad = w * DialogFramePad, plaque = w * DialogPlaqueHeight, portrait = w * DialogPortraitHeight;
        excludes.Add(new RectangleF(r.X, r.Y - pad, w, r.Height + pad * 2));
        excludes.Add(new RectangleF(r.X + w * (0.5f - DialogPlaqueHalfWidth), r.Y - plaque, w * DialogPlaqueHalfWidth * 2, plaque));
        excludes.Add(new RectangleF(r.Right - w * DialogPortraitWidth, r.Y - portrait, w * DialogPortraitWidth, portrait));
    }

    static void UpdatePopup(Popup popup, bool visible)
    {
        popup.Visible = visible;
        popup.Box = default;
        if (!visible)
            return;
        var pr = popup.El.GetClientRect();
        var box = new RectangleF(pr.X, pr.Y, pr.Width, pr.Height);
        UnionChildren(popup.El, 0, ref box);
        popup.Box = box;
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
        var parts = hudParts;
        parts.Clear();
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

        parts.Sort(ByLeft);
        var clusters = hudClusters;
        clusters.Clear();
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

    internal string TextureFile(Element el)
    {
        if (textureNames.TryGetValue(el.Address, out var cached))
            return cached;
        var raw = el.TextureNameRaw;
        string file = "";
        if (!string.IsNullOrEmpty(raw))
        {
            int bar = raw.IndexOf('|');
            if (bar >= 0)
                raw = raw[..bar];
            file = raw[(raw.LastIndexOf('/') + 1)..];
        }
        if (file.Length > 0)
            textureNames[el.Address] = file;
        return file;
    }

    internal bool Excluded(Vector2 p, float radius) => Excluded(p.X - radius, p.Y - radius, p.X + radius, p.Y + radius);

    internal bool Excluded(float x0, float y0, float x1, float y1)
    {
        foreach (var r in excludes)
            if (x1 > r.Left && x0 < r.Right && y1 > r.Top && y0 < r.Bottom)
                return true;
        return false;
    }

    internal bool ExcludedByUi(float x0, float y0, float x1, float y1)
    {
        int n = Math.Min(uiExcludeCount, excludes.Count);
        for (int i = 0; i < n; i++)
        {
            var r = excludes[i];
            if (x1 > r.Left && x0 < r.Right && y1 > r.Top && y0 < r.Bottom)
                return true;
        }
        return false;
    }

    void AddIconExcludes(StaticAtlas st, DynAtlas dy, RenderExtras x, RectangleF bounds)
    {
        int n = Math.Min(st.Count, x.IconBox.Length);
        for (int i = 0; i < n; i++)
        {
            var box = x.IconBox[i];
            if (box.Z <= 0 || StateAt(dy, i) == NodeState.Hidden || !Drawable(st.Flags[i]))
                continue;
            var p = screen[i];
            if (bounds.Contains(p.X, p.Y))
                excludes.Add(new RectangleF(p.X + box.X, p.Y + box.Y, box.Z, box.W));
        }
        foreach (var nb in x.Buttons)
        {
            if (nb.Node >= st.Count || !Drawable(st.Flags[nb.Node]))
                continue;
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
