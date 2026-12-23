using System.Drawing;
using System.Numerics;
using System.Text;
using System.Text.Json;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;

namespace ExileMapsLite;

internal sealed class ExpeditionModule : AtlasModule, ISearchSource
{
    const string ExpeditionKind = "Ocean_Reveal";
    const string ModuleName = "Expedition";
    const long SnapshotGapMs = 1000;

    public ExpeditionModule(ExileMapsLite host) : base(host)
    {
        LoadRumors();
    }

    public override void AreaChange()
    {
        panels.Clear();
        popupHold = null;
    }

    public override void Tick(in ModuleFrame f)
    {
        long version = Host.cache.Version;
        if (version == 0)
        {
            DropAll();
            RebuildSearch();
            return;
        }
        bool stepsRebuilt = false;
        if (version != stepsVersion)
        {
            stepsVersion = version;
            try { BuildSteps(f.Static, f.Dyn); }
            catch (Exception ex) { Host.ModuleError(ModuleName, "steps", ex); }
            stepsRebuilt = true;
        }
        if (stepsRebuilt || !ReferenceEquals(snapshot, searchSnapshot))
            RebuildSearch();
        if (!f.AtlasVisible)
            return;
        long now = Environment.TickCount64;
        if (now - lastSnapshotMs < SnapshotGapMs)
            return;
        lastSnapshotMs = now;
        if (Interlocked.CompareExchange(ref snapshotBusy, 1, 0) != 0)
            return;
        int gen = Volatile.Read(ref snapshotGen);
        Task.Run(() => RunSnapshot(gen));
    }

    long lastSnapshotMs;
    int snapshotBusy;
    int snapshotGen;
    volatile bool disposed;

    #region Rumours

    public sealed record RumorInfo(string Text, string Content, string Description);

    sealed class RumorDef
    {
        public string Content { get; set; }
        public string Description { get; set; }
    }

    readonly Dictionary<string, RumorInfo> rumors = [];

    void LoadRumors()
    {
        try
        {
            var path = Path.Combine(Host.DirectoryFullName, "Modules", "Expedition", "rumors.json");
            if (!File.Exists(path))
            {
                Host.LogError($"ExileMapsLite Expedition: rumors.json missing: {path}");
                return;
            }
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var defs = JsonSerializer.Deserialize<Dictionary<string, RumorDef>>(File.ReadAllText(path), options);
            if (defs == null)
                return;
            foreach (var (text, def) in defs)
                rumors[text] = new RumorInfo(text, def?.Content, def?.Description);
        }
        catch (Exception ex)
        {
            rumors.Clear();
            Host.LogError($"ExileMapsLite Expedition: rumors.json load failed: {ex.Message}");
        }
    }

    float RumorWeight(string text) => Host.Settings.Expedition.Weights.GetValueOrDefault(text);

    #endregion

    #region Regions

    public sealed class Region
    {
        public int Id;
        public Vector2i RegionCoord;
        public List<Vector2i> ButtonCoords = [];
        public List<Vector2i> MapCoords = [];
        public Dictionary<string, int> Rumors = [];
    }

    sealed class RegionSnapshot(List<Region> regions, List<ButtonRef> buttons)
    {
        public static readonly RegionSnapshot Empty = new([], []);
        public readonly List<Region> Regions = regions;
        public readonly List<ButtonRef> Buttons = buttons;
    }

    volatile RegionSnapshot snapshot = RegionSnapshot.Empty;
    RegionSnapshot frameSnapshot = RegionSnapshot.Empty;

    List<Region> regions => snapshot.Regions;

    float RegionScore(Region r)
    {
        float score = 0f;
        foreach (var (text, count) in r.Rumors)
            score += RumorWeight(text) * count;
        return score;
    }

    void RunSnapshot(int gen)
    {
        try
        {
            var built = BuildSnapshot();
            if (built != null && !disposed && gen == Volatile.Read(ref snapshotGen))
                snapshot = built;
        }
        catch (Exception ex)
        {
            Host.ModuleError(ModuleName, "snapshot", ex);
        }
        finally
        {
            Volatile.Write(ref snapshotBusy, 0);
        }
    }

    RegionSnapshot BuildSnapshot()
    {
        var buttons = Host.Atlas?.Buttons;
        if (buttons == null || buttons.Count == 0)
        {
            var current = snapshot;
            return current.Buttons.Count == 0 ? null : new RegionSnapshot(current.Regions, []);
        }
        var built = new List<Region>();
        var cached = new List<ButtonRef>();
        var byRegion = new Dictionary<Vector2i, Region>();
        foreach (var b in buttons)
        {
            if (b == null || b.ButtonType?.Id != ExpeditionKind)
                continue;
            var coord = b.RegionCoordinate;
            cached.Add(new ButtonRef(b, b.Coordinate, coord));
            if (!byRegion.TryGetValue(coord, out var region))
            {
                region = new Region { RegionCoord = coord };
                var nodes = b.RegionNodes;
                if (nodes != null)
                    foreach (var n in nodes)
                        if (n != null)
                            region.MapCoords.Add(n.Coordinate);
                var rumorCounts = b.Rumors;
                if (rumorCounts != null)
                    foreach (var (k, v) in rumorCounts)
                        region.Rumors[k] = v;
                byRegion[coord] = region;
                built.Add(region);
            }
            region.ButtonCoords.Add(b.Coordinate);
        }
        built.Sort((a, b) => a.RegionCoord.X != b.RegionCoord.X ? a.RegionCoord.X.CompareTo(b.RegionCoord.X) : a.RegionCoord.Y.CompareTo(b.RegionCoord.Y));
        for (int i = 0; i < built.Count; i++)
            built[i].Id = i + 1;
        return new RegionSnapshot(built, cached);
    }

    #endregion

    #region Nearest

    int[] steps = [];
    int stepsCount;
    int[] queue = [];
    long stepsVersion;

    void DropAll()
    {
        if (stepsVersion == 0 && stepsCount == 0 && ReferenceEquals(snapshot, RegionSnapshot.Empty) && panels.Count == 0 && popupHold == null)
            return;
        Interlocked.Increment(ref snapshotGen);
        snapshot = RegionSnapshot.Empty;
        panels.Clear();
        popupHold = null;
        stepsCount = 0;
        stepsVersion = 0;
    }

    void BuildSteps(StaticAtlas st, DynAtlas dy)
    {
        int count = st.Count;
        if (count == 0 || st.Flags.Length < count || st.AdjOffset.Length < count + 1)
        {
            stepsCount = 0;
            return;
        }
        if (steps.Length < count)
        {
            steps = new int[Math.Max(count, steps.Length * 2)];
            queue = new int[steps.Length];
        }
        Array.Fill(steps, -1, 0, count);
        stepsCount = count;

        int known = Math.Min(Math.Min(count, dy.Count), dy.State.Length);
        int head = 0, tail = 0;
        for (int i = 0; i < known; i++)
        {
            if ((st.Flags[i] & NodeFlag.Dead) != 0 || dy.State[i] != (byte)NodeState.Visited)
                continue;
            steps[i] = 0;
            queue[tail++] = i;
        }
        while (head < tail)
        {
            int u = queue[head++];
            int next = steps[u] + 1;
            int end = Math.Min(st.AdjOffset[u + 1], st.AdjEdge.Length);
            for (int k = st.AdjOffset[u]; k < end; k++)
            {
                int e = st.AdjEdge[k];
                if ((uint)e >= (uint)st.EdgeA.Length || (uint)e >= (uint)st.EdgeB.Length)
                    continue;
                int v = st.EdgeA[e] == u ? st.EdgeB[e] : st.EdgeA[e];
                if ((uint)v >= (uint)count || steps[v] != -1 || (st.Flags[v] & NodeFlag.Dead) != 0)
                    continue;
                steps[v] = next;
                queue[tail++] = v;
            }
        }
    }

    int StepsOf(StaticAtlas st, Vector2i coord)
    {
        if (stepsCount == 0 || !st.Index.TryGetValue(coord, out int id))
            return -1;
        return (uint)id < (uint)stepsCount ? steps[id] : -1;
    }

    Vector2i? NearestMapCoord(Region r)
    {
        var st = Host.cache.Static;
        if (r.MapCoords.Count == 0 || st.Count == 0 || stepsCount == 0)
            return null;
        Vector2i? best = null;
        int bestSteps = int.MaxValue;
        foreach (var c in r.MapCoords)
        {
            int s = StepsOf(st, c);
            if (s < 0)
                continue;
            if (s < bestSteps)
            {
                bestSteps = s;
                best = c;
            }
        }
        return best ?? r.MapCoords[0];
    }

    #endregion

    #region Search

    int searchRevision;
    int searchHash;
    RegionSnapshot searchSnapshot;
    volatile Dictionary<Vector2i, List<Region>> searchMap = [];

    public int SearchRevision => Volatile.Read(ref searchRevision);

    void RebuildSearch()
    {
        var current = snapshot;
        searchSnapshot = current;
        var map = new Dictionary<Vector2i, List<Region>>();
        foreach (var r in current.Regions)
        {
            var nearest = NearestMapCoord(r);
            if (nearest == null)
                continue;
            if (!map.TryGetValue(nearest.Value, out var list))
                map[nearest.Value] = list = [];
            list.Add(r);
        }
        int hash = 0;
        foreach (var (coord, list) in map)
        {
            int keys = 0;
            foreach (var r in list)
                foreach (var text in r.Rumors.Keys)
                    keys += text.GetHashCode();
            hash += HashCode.Combine(coord.X, coord.Y, keys);
        }
        searchMap = map;
        if (hash != searchHash)
        {
            searchHash = hash;
            Interlocked.Increment(ref searchRevision);
        }
    }

    public void AddSearchText(int nodeId, SearchSink sink)
    {
        var st = Host.cache.Static;
        if ((uint)nodeId >= (uint)st.Count || nodeId >= st.Coord.Length)
            return;
        if (!searchMap.TryGetValue(st.Coord[nodeId], out var regionsAt))
            return;
        foreach (var r in regionsAt)
            foreach (var text in r.Rumors.Keys)
                sink.Add(SearchField.Rumour, text);
    }

    public bool SearchUnread(int nodeId) => false;

    #endregion

    #region Tint

    static System.Drawing.Color RegionTint(Region r)
    {
        int seed = unchecked(r.RegionCoord.X * 73856093 ^ r.RegionCoord.Y * 19349663) & 0x7fffffff;
        float h = (seed % 1000) * 0.61803398875f;
        h -= MathF.Floor(h);
        return FromHsv(h * 360f, 0.55f, 1f);
    }

    static System.Drawing.Color FromHsv(float hue, float saturation, float value)
    {
        float c = value * saturation;
        float x = c * (1f - MathF.Abs(hue / 60f % 2f - 1f));
        float m = value - c;
        float r, g, b;
        if (hue < 60f) { r = c; g = x; b = 0; }
        else if (hue < 120f) { r = x; g = c; b = 0; }
        else if (hue < 180f) { r = 0; g = c; b = x; }
        else if (hue < 240f) { r = 0; g = x; b = c; }
        else if (hue < 300f) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return System.Drawing.Color.FromArgb(255, (int)MathF.Round((r + m) * 255f), (int)MathF.Round((g + m) * 255f), (int)MathF.Round((b + m) * 255f));
    }

    #endregion

    #region Scan

    const float PopupGap = 8f;

    const long PopupRefreshMs = 250;

    readonly record struct ButtonRef(ExileCore2.PoEMemory.Elements.AtlasElements.AtlasButtonNode Node, Vector2i Coord, Vector2i Region);

    readonly HashSet<Vector2i> visibleButtonCoords = [];
    Vector2i? hoverRegion;
    ExileCore2.PoEMemory.Element popup;
    ExileCore2.PoEMemory.Element popupHold;
    Vector2i popupHoldCoord;
    long popupHoldMs;
    bool popupFresh;
    bool popupHasRows;
    long lastScanErrorMs;

    void ScanButtons()
    {
        visibleButtonCoords.Clear();
        hoverRegion = null;
        popup = null;
        var list = frameSnapshot.Buttons;
        try
        {
            var mouse = ImGui.GetMousePos();
            bool popupHit = false;
            for (int i = 0; i < list.Count; i++)
            {
                var br = list[i];
                var b = br.Node;
                if (!b.IsVisible)
                    continue;
                visibleButtonCoords.Add(br.Coord);
                var rect = b.GetClientRect();
                if (rect.Width <= 0 || !rect.Contains(mouse.X, mouse.Y))
                    continue;
                hoverRegion = br.Region;
                if (popupHit)
                    continue;
                long now = Environment.TickCount64;
                if (popupHold != null && popupHoldCoord.Equals(br.Coord) && now - popupHoldMs < PopupRefreshMs)
                {
                    popup = popupHold;
                    popupHit = true;
                    continue;
                }
                var children = b.Children;
                var tip = children != null && children.Count > 0 ? children[0]?.Tooltip : null;
                if (tip == null)
                    continue;
                var tr = tip.GetClientRect();
                if (tr.Width <= 0 || tr.Height <= 0)
                    continue;
                popup = popupHold = tip;
                popupHoldCoord = br.Coord;
                popupHoldMs = now;
                popupFresh = true;
                popupHit = true;
            }
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (lastScanErrorMs == 0 || now - lastScanErrorMs > 10000)
            {
                lastScanErrorMs = now;
                Host.LogError($"ExileMapsLite Expedition button scan failed: {ex.Message}");
            }
        }
        if (popup == null)
            popupHold = null;
    }

    #endregion

    #region Highlight

    public readonly HashSet<Vector2i> highlighted = [];

    public bool IsHighlighted(Region r)
    {
        if (r.MapCoords.Count == 0)
            return false;
        foreach (var c in r.MapCoords)
            if (!highlighted.Contains(c))
                return false;
        return true;
    }

    public void SetHighlighted(Region r, bool on)
    {
        foreach (var c in r.MapCoords)
        {
            if (on)
                highlighted.Add(c);
            else
                highlighted.Remove(c);
        }
    }

    #endregion

    #region Markers

    const float MarkerHoverGrow = 3f;
    const float MarkerHoverSlack = 4f;
    const float MarkerSquareRounding = 3f;
    const float HoverRingWidth = 3f;
    const float RingGap = 4f;
    const int CircleSegments = 24;
    static readonly byte[] MarkerGlyph = "E"u8.ToArray();

    Region hoverMarker;
    float markerGlyphSize = -1f;
    Vector2 markerGlyphExtent;

    static bool Drawable(byte flags) => (flags & NodeFlag.HasPos) != 0 && (flags & (NodeFlag.Dead | NodeFlag.Ghost)) == 0;

    bool NodePos(in ModuleFrame f, Vector2i coord, out Vector2 pos)
    {
        pos = default;
        var st = f.Static;
        if (!st.Index.TryGetValue(coord, out int i) || i >= st.Count || i >= st.Flags.Length || i >= f.Screen.Length || !Drawable(st.Flags[i]))
            return false;
        pos = f.Screen[i];
        return true;
    }

    bool RegionRevealed(Region r, out Vector2i coord)
    {
        foreach (var c in r.ButtonCoords)
        {
            if (visibleButtonCoords.Contains(c))
            {
                coord = c;
                return true;
            }
        }
        coord = default;
        return false;
    }

    Vector2i? BestButton(in ModuleFrame f, Region r)
    {
        Vector2i? best = null;
        int bestSteps = int.MaxValue;
        foreach (var c in r.ButtonCoords)
        {
            if (!NodePos(f, c, out _))
                continue;
            int s = StepsOf(f.Static, c);
            int key = s < 0 ? int.MaxValue : s;
            if (best == null || key < bestSteps)
            {
                best = c;
                bestSteps = key;
            }
        }
        return best;
    }

    unsafe void DrawMarker(in ModuleFrame f, ImDrawListPtr dl, ImFontPtr font, float fontSize, Region r, Vector2i coord, Vector2 mouse)
    {
        if (!NodePos(f, coord, out var pos))
            return;
        var s = Host.Settings.Expedition;
        float size = s.MarkerSize;
        float top = Host.IconTop(coord) ?? pos.Y - 16f;
        var center = new Vector2(pos.X, top - size - 2f);
        float dx = mouse.X - center.X, dy = mouse.Y - center.Y;
        float reach = size + MarkerHoverSlack;
        bool hover = dx * dx + dy * dy <= reach * reach;
        if (!f.Bounds.Contains(center.X, center.Y) || Host.Excluded(center, size + s.OutlineWidth))
            return;
        if (hover)
            hoverMarker = r;
        float radius = hover ? size + MarkerHoverGrow : size;
        uint fill = Color.FromArgb((int)MathF.Round(Math.Clamp(s.FillOpacity, 0f, 1f) * 255f), RegionTint(r)).ToImgui();
        DrawShape(dl, s.Shape, center, radius, fill, Color.FromArgb(s.OutlineArgb).ToImgui(), s.OutlineWidth);
        if (!s.ShowLetter)
            return;
        if (markerGlyphSize != fontSize)
        {
            markerGlyphSize = fontSize;
            markerGlyphExtent = font.CalcTextSizeA(fontSize, float.MaxValue, 0f, "E");
        }
        var at = new Vector2(MathF.Round(center.X - markerGlyphExtent.X / 2f), MathF.Round(center.Y - markerGlyphExtent.Y / 2f));
        fixed (byte* text = MarkerGlyph)
            dl.AddText(font, fontSize, at, Color.FromArgb(s.LetterArgb).ToImgui(), text, text + MarkerGlyph.Length);
    }

    static void DrawShape(ImDrawListPtr dl, MarkerShape shape, Vector2 c, float r, uint fill, uint outline, float width)
    {
        bool stroke = width > 0f;
        switch (shape)
        {
            case MarkerShape.Square:
            {
                float h = r * 0.88f;
                var min = new Vector2(c.X - h, c.Y - h);
                var max = new Vector2(c.X + h, c.Y + h);
                dl.AddRectFilled(min, max, fill, MarkerSquareRounding);
                if (stroke)
                    dl.AddRect(min, max, outline, MarkerSquareRounding, width, ImDrawFlags.None);
                break;
            }
            case MarkerShape.Diamond:
            {
                float h = r * 1.2f;
                var a = new Vector2(c.X, c.Y - h);
                var b = new Vector2(c.X + h, c.Y);
                var d = new Vector2(c.X, c.Y + h);
                var e = new Vector2(c.X - h, c.Y);
                dl.AddQuadFilled(a, b, d, e, fill);
                if (stroke)
                    dl.AddQuad(a, b, d, e, outline, width);
                break;
            }
            default:
                dl.AddCircleFilled(c, r, fill, CircleSegments);
                if (stroke)
                    dl.AddCircle(c, r, outline, CircleSegments, width);
                break;
        }
    }

    void DrawMarkers(in ModuleFrame f, ImDrawListPtr dl, ImFontPtr font, float fontSize, Vector2 mouse)
    {
        var mode = Host.Settings.Expedition.Mode;
        if (mode == MarkerMode.Off)
            return;
        var list = frameSnapshot.Regions;
        for (int n = 0; n < list.Count; n++)
        {
            var r = list[n];
            if (RegionRevealed(r, out _))
                continue;
            if (mode == MarkerMode.Nearest)
            {
                var c = BestButton(f, r);
                if (c != null)
                    DrawMarker(f, dl, font, fontSize, r, c.Value, mouse);
            }
            else
            {
                foreach (var c in r.ButtonCoords)
                    DrawMarker(f, dl, font, fontSize, r, c, mouse);
            }
        }
    }

    #endregion

    #region Rings

    void DrawRings(in ModuleFrame f, ImDrawListPtr dl, Region r, uint color)
    {
        float radius = Host.Settings.Nodes.Radius + RingGap;
        foreach (var c in r.MapCoords)
        {
            if (!NodePos(f, c, out var p) || !f.Bounds.Contains(p.X, p.Y) || Host.Excluded(p, radius + HoverRingWidth))
                continue;
            dl.AddCircle(p, radius, color, CircleSegments, HoverRingWidth);
        }
    }

    void DrawHighlights(in ModuleFrame f, ImDrawListPtr dl)
    {
        if (highlighted.Count == 0)
            return;
        uint color = Color.FromArgb(Host.Settings.Expedition.HighlightArgb).ToImgui();
        float radius = Host.Settings.Nodes.Radius + RingGap;
        foreach (var c in highlighted)
        {
            if (!NodePos(f, c, out var p) || !f.Bounds.Contains(p.X, p.Y) || Host.Excluded(p, radius + HoverRingWidth))
                continue;
            dl.AddCircle(p, radius, color, CircleSegments, HoverRingWidth);
        }
    }

    #endregion

    #region Panels

    const float PanelPad = 6f;
    const float PanelRounding = 5f;
    const float PopupPad = 8f;
    const float PanelGap = 2f;
    const float WeightRange = 10f;
    const float WeightMin = 0.5f;
    const long MaxPanels = 256;

    static readonly uint WhiteArgb = Color.White.ToImgui();
    static readonly uint PanelBg = Color.FromArgb(200, 20, 20, 20).ToImgui();
    static readonly uint DescArgb = Color.FromArgb(180, 180, 180, 180).ToImgui();
    static readonly Color BadColor = Color.FromArgb(255, 220, 70, 70);
    static readonly Color GoodColor = Color.FromArgb(255, 80, 200, 90);

    sealed class PanelLine
    {
        public string Text;
        public byte[] Utf8;
        public uint Color;
        public Vector2 Size;
    }

    sealed class Panel
    {
        public readonly List<PanelLine> Lines = [];
        public int Revision;
        public int Sig;
        public float FontSize;
        public float Width, Height, LineHeight;
    }

    readonly struct Row(string Text, RumorInfo Info, float Weight)
    {
        public readonly string Text = Text;
        public readonly RumorInfo Info = Info;
        public readonly float Weight = Weight;
    }

    readonly Dictionary<int, Panel> panels = [];
    readonly List<Row> rowScratch = [];
    readonly List<string> textScratch = [];
    readonly HashSet<string> seenScratch = [];
    Panel popupPanel;

    static Color WeightColor(float w)
    {
        float t = Math.Clamp((w + WeightRange) / (WeightRange * 2f), 0f, 1f);
        return t < 0.5f ? Lerp(BadColor, Color.White, t * 2f) : Lerp(Color.White, GoodColor, (t - 0.5f) * 2f);
    }

    static Color Lerp(Color a, Color b, float t) => Color.FromArgb(
        255,
        (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));

    uint RumorColor(float w) =>
        Host.Settings.Expedition.ColorByWeight && MathF.Abs(w) >= WeightMin ? WeightColor(w).ToImgui() : WhiteArgb;

    static int RumorSig(Region r)
    {
        int h = unchecked(r.RegionCoord.X * 31 + r.RegionCoord.Y);
        foreach (var kv in r.Rumors)
            h = unchecked((h * 397) ^ kv.Key.GetHashCode() ^ kv.Value);
        return h;
    }

    static int TextsSig(List<string> texts)
    {
        int h = texts.Count;
        foreach (var t in texts)
            h = unchecked((h * 397) ^ t.GetHashCode());
        return h;
    }

    PanelLine MakeLine(ImFontPtr font, float fontSize, string text, uint color)
    {
        return new PanelLine
        {
            Text = text,
            Utf8 = Encoding.UTF8.GetBytes(text),
            Color = color,
            Size = font.CalcTextSizeA(fontSize, float.MaxValue, 0f, text),
        };
    }

    void FillPanel(Panel p, ImFontPtr font, float fontSize, string title, uint titleColor, bool descriptions, float pad)
    {
        p.Lines.Clear();
        p.Lines.Add(MakeLine(font, fontSize, title, titleColor));
        rowScratch.Sort(static (a, b) =>
        {
            int c = b.Weight.CompareTo(a.Weight);
            return c != 0 ? c : string.CompareOrdinal(a.Text, b.Text);
        });
        foreach (var row in rowScratch)
        {
            var info = row.Info;
            string line = info == null ? $"- ({row.Text})" : string.IsNullOrEmpty(info.Text) ? $"- {info.Content}" : $"- {info.Content} ({info.Text})";
            p.Lines.Add(MakeLine(font, fontSize, line, RumorColor(row.Weight)));
            if (descriptions && info != null && !string.IsNullOrEmpty(info.Description))
                p.Lines.Add(MakeLine(font, fontSize, "    " + info.Description, DescArgb));
        }
        float w = 0f, h = 0f;
        foreach (var l in p.Lines)
        {
            if (l.Size.X > w)
                w = l.Size.X;
            if (l.Size.Y > h)
                h = l.Size.Y;
        }
        p.LineHeight = h;
        p.Width = w + pad * 2f;
        p.Height = h * p.Lines.Count + pad * 2f;
        p.FontSize = fontSize;
        p.Revision = Host.Settings.Expedition.Revision;
    }

    Panel RegionPanel(Region r, bool hovered, ImFontPtr font, float fontSize)
    {
        int key = r.Id * 2 + (hovered ? 1 : 0);
        int sig = RumorSig(r);
        int revision = Host.Settings.Expedition.Revision;
        if (panels.TryGetValue(key, out var p) && p.Sig == sig && p.Revision == revision && p.FontSize == fontSize)
            return p;
        if (panels.Count > MaxPanels)
            panels.Clear();
        rowScratch.Clear();
        foreach (var kv in r.Rumors)
        {
            rumors.TryGetValue(kv.Key, out var info);
            rowScratch.Add(new Row(kv.Key, info, RumorWeight(kv.Key)));
        }
        if (rowScratch.Count == 0)
            return null;
        p ??= new Panel();
        FillPanel(p, font, fontSize, $"Expedition #{r.Id}", Color.FromArgb(255, RegionTint(r)).ToImgui(), hovered, PanelPad);
        p.Sig = sig;
        panels[key] = p;
        return p;
    }

    unsafe void DrawPanel(ImDrawListPtr dl, ImFontPtr font, Panel p, Vector2 at, float pad)
    {
        dl.AddRectFilled(at, at + new Vector2(p.Width, p.Height), PanelBg, PanelRounding);
        float y = at.Y + pad;
        foreach (var l in p.Lines)
        {
            fixed (byte* text = l.Utf8)
                dl.AddText(font, p.FontSize, new Vector2(at.X + pad, y), l.Color, text, text + l.Utf8.Length);
            y += p.LineHeight;
        }
    }

    void PlaceAnchored(in ModuleFrame f, ImDrawListPtr dl, ImFontPtr font, Panel p, Vector2 anchor, float top, float bottom, bool below)
    {
        float x = Math.Clamp(anchor.X - p.Width / 2f, 0f, MathF.Max(0f, f.Window.X - p.Width));
        float y = below ? bottom + PanelGap : top - p.Height - PanelGap;
        if (below && y + p.Height > f.Window.Y)
            y = top - p.Height - PanelGap;
        else if (!below && y < 0f)
            y = bottom + PanelGap;
        y = Math.Clamp(y, 0f, MathF.Max(0f, f.Window.Y - p.Height));
        if (Host.ExcludedByUi(x, y, x + p.Width, y + p.Height))
            return;
        DrawPanel(dl, font, p, new Vector2(x, y), PanelPad);
    }

    void DrawRegionPanels(in ModuleFrame f, ImDrawListPtr dl, ImFontPtr font, float fontSize, Vector2 mouse)
    {
        float nodeRadius = Host.Settings.Nodes.Radius;
        var list = frameSnapshot.Regions;
        for (int n = 0; n < list.Count; n++)
        {
            var r = list[n];
            if (!RegionRevealed(r, out var coord))
                continue;
            if (hoverRegion is { } hr && hr.Equals(r.RegionCoord))
                continue;
            if (!NodePos(f, coord, out var pos) || !f.Bounds.Contains(pos.X, pos.Y))
                continue;
            float dx = mouse.X - pos.X, dy = mouse.Y - pos.Y;
            float reach = nodeRadius + MarkerHoverSlack;
            bool hovered = dx * dx + dy * dy <= reach * reach;
            var p = RegionPanel(r, hovered, font, fontSize);
            if (p == null)
                continue;
            PlaceAnchored(f, dl, font, p, pos, pos.Y - nodeRadius, pos.Y + nodeRadius, true);
        }
        var hm = hoverMarker;
        if (hm == null)
            return;
        var hp = RegionPanel(hm, true, font, fontSize);
        if (hp == null)
            return;
        float best = float.MaxValue;
        Vector2 at = default;
        float top = 0f;
        bool found = false;
        foreach (var c in hm.ButtonCoords)
        {
            if (!NodePos(f, c, out var pos))
                continue;
            float dx = mouse.X - pos.X, dy = mouse.Y - (Host.IconTop(c) ?? pos.Y - 16f);
            float d = dx * dx + dy * dy;
            if (d < best)
            {
                best = d;
                at = pos;
                top = (Host.IconTop(c) ?? pos.Y - 16f) - (Host.Settings.Expedition.MarkerSize + MarkerHoverGrow) * 2f - 2f;
                found = true;
            }
        }
        if (found)
            PlaceAnchored(f, dl, font, hp, at, top, top + (Host.Settings.Expedition.MarkerSize + MarkerHoverGrow) * 2f, false);
    }

    #endregion

    #region Popup

    void ReadPopup(ExileCore2.PoEMemory.Element e, int depth)
    {
        if (e == null || depth > 6 || textScratch.Count >= 40)
            return;
        var t = e.Text;
        if (!string.IsNullOrWhiteSpace(t) && rumors.ContainsKey(t) && seenScratch.Add(t))
            textScratch.Add(t);
        var children = e.Children;
        if (children == null)
            return;
        for (int i = 0; i < children.Count; i++)
            ReadPopup(children[i], depth + 1);
    }

    void DecodePopup(ImFontPtr font, float fontSize)
    {
        popupFresh = false;
        textScratch.Clear();
        seenScratch.Clear();
        ReadPopup(popup, 0);
        popupHasRows = textScratch.Count > 0;
        if (!popupHasRows)
            return;
        int sig = TextsSig(textScratch);
        int revision = Host.Settings.Expedition.Revision;
        var p = popupPanel;
        if (p != null && p.Sig == sig && p.Revision == revision && p.FontSize == fontSize)
            return;
        p ??= popupPanel = new Panel();
        rowScratch.Clear();
        foreach (var t in textScratch)
            rowScratch.Add(new Row(t, rumors[t], RumorWeight(t)));
        FillPanel(p, font, fontSize, "Rumours", WhiteArgb, true, PopupPad);
        p.Sig = sig;
    }

    void DrawPopupPanel(in ModuleFrame f, ImDrawListPtr dl, ImFontPtr font, float fontSize)
    {
        if (popup == null)
            return;
        var rect = popup.GetClientRect();
        if (rect.Width <= 0 || rect.Height <= 0)
            return;
        var p = popupPanel;
        if (popupFresh || (popupHasRows && (p == null || p.Revision != Host.Settings.Expedition.Revision || p.FontSize != fontSize)))
        {
            DecodePopup(font, fontSize);
            p = popupPanel;
        }
        if (!popupHasRows || p == null)
            return;
        float x = rect.Right + PopupGap;
        if (x + p.Width > f.Window.X)
            x = MathF.Max(0f, rect.Left - PopupGap - p.Width);
        float y = Math.Clamp(rect.Top, 0f, MathF.Max(0f, f.Window.Y - p.Height));
        if (Host.ExcludedByUi(x, y, x + p.Width, y + p.Height))
            return;
        DrawPanel(dl, font, p, new Vector2(x, y), PopupPad);
    }

    #endregion

    #region Settings tab

    const string UnknownContent = "(unknown content)";

    string weightSearch = "";
    string regionSearch = "";
    List<RumorInfo> knownRows;
    List<Region> weightRowsFor;
    readonly List<RumorInfo> weightRows = [];
    readonly List<RumorInfo> unknownRows = [];
    readonly HashSet<string> unknownSeen = [];
    readonly List<Region> regionView = [];
    readonly List<KeyValuePair<string, int>> regionRumorRows = [];
    readonly Dictionary<Vector2i, Vector2i> waypointedBy = [];

    Comparison<Region> regionOrder;
    Comparison<KeyValuePair<string, int>> rumorRowOrder;

    public override void Dispose()
    {
        disposed = true;
        base.Dispose();
        waypointedBy.Clear();
    }

    public override void DrawSettings()
    {
        if (!ImGui.BeginTabBar("##exp_tabs"))
            return;
        try
        {
            if (ImGui.BeginTabItem("General"))
            {
                try { DrawGeneral(); }
                finally { ImGui.EndTabItem(); }
            }
            if (ImGui.BeginTabItem("Weights"))
            {
                try { DrawWeights(); }
                finally { ImGui.EndTabItem(); }
            }
            if (ImGui.BeginTabItem("Regions"))
            {
                try { DrawRegionList(); }
                finally { ImGui.EndTabItem(); }
            }
        }
        finally { ImGui.EndTabBar(); }
    }

    static Vector4 ArgbToVec(int argb) => ModuleWidgets.ArgbToVec(argb);

    static int VecToArgb(Vector4 v) => ModuleWidgets.VecToArgb(v);

    bool WeightTint(float w, out Vector4 tint)
    {
        tint = default;
        if (!Host.Settings.Expedition.ColorByWeight || MathF.Abs(w) < WeightMin)
            return false;
        var c = WeightColor(w);
        tint = new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
        return true;
    }

    static bool Contains(string haystack, string needle) =>
        haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    static bool Matches(string search, string text, string content, string description) =>
        search.Length == 0 || Contains(text, search) || Contains(content, search) || Contains(description, search);

    void DrawGeneral()
    {
        var s = Host.Settings.Expedition;
        int mode = (int)s.Mode;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.Combo("Marker mode##exp_mode", ref mode, "Off\0Nearest\0All\0"))
        {
            s.Mode = (MarkerMode)mode;
            s.Touch();
        }

        bool byWeight = s.ColorByWeight;
        if (ImGui.Checkbox("Color rumours by weight##exp_cbw", ref byWeight))
        {
            s.ColorByWeight = byWeight;
            s.Touch();
        }

        var color = ArgbToVec(s.HighlightArgb);
        if (ImGui.ColorEdit4("Highlight colour##exp_hl", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar))
        {
            s.HighlightArgb = VecToArgb(color);
            s.Touch();
        }

        ImGui.SeparatorText("Marker style");
        int shape = (int)s.Shape;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.Combo("Shape##exp_shape", ref shape, "Circle\0Square\0Diamond\0"))
            s.Shape = (MarkerShape)shape;

        float size = s.MarkerSize;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("Size##exp_size", ref size, 6f, 24f, "%.0f"))
            s.MarkerSize = size;

        float outlineWidth = s.OutlineWidth;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("Outline width##exp_ow", ref outlineWidth, 0f, 5f, "%.1f"))
            s.OutlineWidth = outlineWidth;

        float opacity = s.FillOpacity * 100f;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("Fill opacity##exp_fo", ref opacity, 10f, 100f, "%.0f%%"))
            s.FillOpacity = opacity / 100f;

        var outline = ArgbToVec(s.OutlineArgb);
        if (ImGui.ColorEdit4("Outline colour##exp_oc", ref outline, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar))
            s.OutlineArgb = VecToArgb(outline);

        bool showLetter = s.ShowLetter;
        if (ImGui.Checkbox("Show letter##exp_sl", ref showLetter))
            s.ShowLetter = showLetter;

        if (s.ShowLetter)
        {
            var letter = ArgbToVec(s.LetterArgb);
            if (ImGui.ColorEdit4("Letter colour##exp_lc", ref letter, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar))
                s.LetterArgb = VecToArgb(letter);
        }

        if (ImGui.Button("Reset marker style##exp_reset"))
        {
            var d = new ExpeditionSettings();
            s.Shape = d.Shape;
            s.MarkerSize = d.MarkerSize;
            s.OutlineWidth = d.OutlineWidth;
            s.FillOpacity = d.FillOpacity;
            s.OutlineArgb = d.OutlineArgb;
            s.ShowLetter = d.ShowLetter;
            s.LetterArgb = d.LetterArgb;
        }
    }

    void EnsureWeightRows()
    {
        if (knownRows == null || knownRows.Count != rumors.Count)
        {
            weightRowsFor = null;
            knownRows = new List<RumorInfo>(rumors.Values);
            knownRows.Sort(static (a, b) =>
            {
                int c = string.Compare(a.Content, b.Content, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.CompareOrdinal(a.Text, b.Text);
            });
        }
        var list = regions;
        if (ReferenceEquals(list, weightRowsFor))
            return;
        weightRowsFor = list;
        unknownRows.Clear();
        unknownSeen.Clear();
        foreach (var r in list)
            foreach (var text in r.Rumors.Keys)
                if (!rumors.ContainsKey(text) && unknownSeen.Add(text))
                    unknownRows.Add(new RumorInfo(text, UnknownContent, ""));
        unknownRows.Sort(static (a, b) => string.CompareOrdinal(a.Text, b.Text));
        weightRows.Clear();
        weightRows.AddRange(knownRows);
        weightRows.AddRange(unknownRows);
    }

    void DrawWeights()
    {
        EnsureWeightRows();
        var s = Host.Settings.Expedition;
        ImGui.SetNextItemWidth(260f);
        ImGui.InputTextWithHint("##exp_wsearch", "Search rumors/content...", ref weightSearch, 100);
        ImGui.SameLine();
        if (ImGui.Button("Clear##exp_wclear"))
            weightSearch = "";

        const ImGuiTableFlags flags = ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit;
        if (!ImGui.BeginTable("##exp_weights", 3, flags, new Vector2(0f, 420f)))
            return;
        try
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthFixed, 170f);
            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Weight", ImGuiTableColumnFlags.WidthFixed, 240f);
            ImGui.TableHeadersRow();
            for (int i = 0; i < weightRows.Count; i++)
            {
                var info = weightRows[i];
                if (!Matches(weightSearch, info.Text, info.Content, info.Description))
                    continue;
                float w = RumorWeight(info.Text);
                ImGui.PushID(info.Text);
                try
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    bool tinted = WeightTint(w, out var tint);
                    if (tinted)
                        ImGui.PushStyleColor(ImGuiCol.Text, tint);
                    try { ImGui.TextUnformatted(info.Content ?? UnknownContent); }
                    finally
                    {
                        if (tinted)
                            ImGui.PopStyleColor();
                    }
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled((info.Description ?? "").Replace("%", "%%"));
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1f);
                    if (ImGui.SliderFloat("##w", ref w, -WeightRange, WeightRange, "%.1f"))
                    {
                        w = MathF.Round(w * 10f) / 10f;
                        if (w == 0f)
                            s.Weights.Remove(info.Text);
                        else
                            s.Weights[info.Text] = w;
                        s.Touch();
                    }
                }
                finally { ImGui.PopID(); }
            }
        }
        finally { ImGui.EndTable(); }
    }

    int CompareRegions(Region a, Region b)
    {
        int c = RegionScore(b).CompareTo(RegionScore(a));
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }

    int CompareRumorRows(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
    {
        int c = RumorWeight(b.Key).CompareTo(RumorWeight(a.Key));
        return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
    }

    bool RegionMatches(Region r, string search)
    {
        if (search.Length == 0)
            return true;
        foreach (var text in r.Rumors.Keys)
        {
            rumors.TryGetValue(text, out var info);
            if (Contains(text, search) || Contains(info?.Content, search))
                return true;
        }
        return false;
    }

    string RegionLabel(Region r)
    {
        string best = null;
        float bestW = float.NegativeInfinity;
        foreach (var text in r.Rumors.Keys)
        {
            float w = RumorWeight(text);
            if (w > bestW && rumors.TryGetValue(text, out var info))
            {
                bestW = w;
                best = info.Content;
            }
        }
        best ??= $"Region {r.RegionCoord.X},{r.RegionCoord.Y}";
        return $"{best}  ({r.MapCoords.Count} maps)";
    }

    bool IsWaypointed(WaypointsModule wp, Vector2i regionCoord)
    {
        if (!waypointedBy.TryGetValue(regionCoord, out var stored))
            return false;
        if (wp != null && wp.Has(stored))
            return true;
        if (wp != null)
            waypointedBy.Remove(regionCoord);
        return false;
    }

    void ToggleWaypoint(WaypointsModule wp, Vector2i regionCoord, Vector2i? nearest)
    {
        try
        {
            if (waypointedBy.TryGetValue(regionCoord, out var stored))
            {
                wp.Remove(stored);
                waypointedBy.Remove(regionCoord);
            }
            else if (nearest != null)
            {
                wp.Add(nearest.Value);
                if (wp.Has(nearest.Value))
                    waypointedBy[regionCoord] = nearest.Value;
            }
        }
        catch (Exception ex) { Host.LogError($"ExileMapsLite Expedition waypoint failed: {ex.Message}"); }
    }

    void DrawRegionList()
    {
        ImGui.SetNextItemWidth(260f);
        ImGui.InputTextWithHint("##exp_rsearch", "Search rumors/content...", ref regionSearch, 100);
        ImGui.SameLine();
        if (ImGui.Button("Clear##exp_rclear"))
            regionSearch = "";
        ImGui.Separator();

        var list = regions;
        if (list.Count == 0)
        {
            ImGui.TextDisabled("No expeditions loaded. Open the atlas.");
            return;
        }
        regionView.Clear();
        foreach (var r in list)
            if (RegionMatches(r, regionSearch))
                regionView.Add(r);
        regionOrder ??= CompareRegions;
        regionView.Sort(regionOrder);
        rumorRowOrder ??= CompareRumorRows;

        var wp = Host.Waypoints;

        foreach (var r in regionView)
        {
            ImGui.PushID(HashCode.Combine(r.RegionCoord.X, r.RegionCoord.Y));
            try
            {
                bool hl = IsHighlighted(r);
                if (ImGui.Checkbox("##hl", ref hl))
                    SetHighlighted(r, hl);
                ImGui.SameLine();

                var nearest = NearestMapCoord(r);
                bool enabled = wp != null;
                bool on = IsWaypointed(wp, r.RegionCoord);
                bool usable = enabled && (on || nearest != null);
                if (!usable)
                    ImGui.BeginDisabled();
                try
                {
                    if (ImGui.SmallButton(on ? "WP-##wp" : "WP##wp") && usable)
                        ToggleWaypoint(wp, r.RegionCoord, nearest);
                }
                finally
                {
                    if (!usable)
                        ImGui.EndDisabled();
                }
                ImGui.SameLine();

                if (ImGui.CollapsingHeader($"{RegionLabel(r)}###exp_{r.RegionCoord.X}_{r.RegionCoord.Y}"))
                    DrawRumorTable(r);
            }
            finally { ImGui.PopID(); }
        }
    }

    void DrawRumorTable(Region r)
    {
        if (!ImGui.BeginTable("##rumor_rows", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
            return;
        try
        {
            ImGui.TableSetupColumn("Possible Rumor", ImGuiTableColumnFlags.WidthFixed, 200f);
            ImGui.TableSetupColumn("x", ImGuiTableColumnFlags.WidthFixed, 30f);
            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthFixed, 160f);
            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();
            regionRumorRows.Clear();
            foreach (var kv in r.Rumors)
                regionRumorRows.Add(kv);
            regionRumorRows.Sort(rumorRowOrder);
            foreach (var (text, count) in regionRumorRows)
            {
                string content = UnknownContent, desc = "";
                if (rumors.TryGetValue(text, out var info))
                {
                    content = info.Content ?? "";
                    desc = info.Description ?? "";
                }
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"\"{text}\"");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(count > 1 ? $"x{count}" : "");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(content);
                ImGui.TableNextColumn();
                ImGui.TextDisabled(desc.Replace("%", "%%"));
            }
        }
        finally { ImGui.EndTable(); }
    }

    #endregion

    #region Frame

    public override void Render(in ModuleFrame f)
    {
        var st = f.Static;
        hoverMarker = null;
        if (!f.AtlasVisible || f.Camera == null || st.Count == 0 || f.Screen.Length < st.Count)
            return;
        frameSnapshot = snapshot;
        ScanButtons();
        var dl = ImGui.GetBackgroundDrawList();
        var font = ImGui.GetFont();
        float fontSize = ImGui.GetFontSize();
        var mouse = ImGui.GetMousePos();

        DrawMarkers(f, dl, font, fontSize, mouse);
        if (hoverMarker != null)
            DrawRings(f, dl, hoverMarker, Color.FromArgb(255, RegionTint(hoverMarker)).ToImgui());
        else if (hoverRegion is { } hr)
        {
            foreach (var r in frameSnapshot.Regions)
            {
                if (r.RegionCoord.Equals(hr))
                {
                    DrawRings(f, dl, r, Color.FromArgb(255, RegionTint(r)).ToImgui());
                    break;
                }
            }
        }
        DrawHighlights(f, dl);
        DrawRegionPanels(f, dl, font, fontSize, mouse);
        DrawPopupPanel(f, dl, font, fontSize);
    }

    #endregion
}
