using System.Globalization;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Helpers;
using ExileCore2.Shared.Nodes;
using GameOffsets2.Native;
using static ExileMapsLite.ModuleWidgets;
using Color = System.Drawing.Color;

namespace ExileMapsLite;

internal sealed partial class WaypointsModule : AtlasModule
{
    const string DeadEndName = "Site of the Chosen";

    readonly HashSet<Vector2i> seen = [];
    StaticAtlas st = StaticAtlas.Empty;
    DynAtlas dy = DynAtlas.Empty;
    int[] steps, parent, parentEdge;
    bool routesDirty, lastAutoRemove;
    long lastVersion;
    int waypointRevision;
    string league;
    bool active;
    readonly Action addChanged, deleteChanged;

    WaypointsSettings Settings => Host.Settings.Waypoints;

    public WaypointsModule(ExileMapsLite host) : base(host)
    {
        Input.RegisterKey(Settings.AddHotkey.Value);
        Input.RegisterKey(Settings.DeleteHotkey.Value);
        addChanged = () => Input.RegisterKey(Settings.AddHotkey.Value);
        deleteChanged = () => Input.RegisterKey(Settings.DeleteHotkey.Value);
        Settings.AddHotkey.OnValueChanged += addChanged;
        Settings.DeleteHotkey.OnValueChanged += deleteChanged;
    }

    public override void Dispose()
    {
        Settings.AddHotkey.OnValueChanged -= addChanged;
        Settings.DeleteHotkey.OnValueChanged -= deleteChanged;
    }

    public override void Tick(in ModuleFrame f)
    {
        st = f.Static ?? StaticAtlas.Empty;
        dy = f.Dyn ?? DynAtlas.Empty;
        long version = Host.cache.Version;
        if (version == 0)
        {
            active = false;
            seen.Clear();
            steps = parent = parentEdge = null;
            lastVersion = 0;
            labels.Clear();
            mapRowsBuilt = default;
            return;
        }

        var current = Host.GameController.IngameState.ServerData.League;
        var bound = Host.BoundLeague;
        active = !string.IsNullOrEmpty(current) && !string.IsNullOrEmpty(bound) && bound == current;
        if (!active)
        {
            seen.Clear();
            steps = parent = parentEdge = null;
            lastVersion = 0;
            labels.Clear();
            mapRowsBuilt = default;
            return;
        }
        if (league != current)
        {
            seen.Clear();
            routesDirty = true;
            league = current;
        }

        Recompute(version);
    }

    internal bool Has(Vector2i mapCoord) => LeagueWaypoints.ContainsKey(Key(mapCoord));

    internal void Add(Vector2i mapCoord)
    {
        if (active)
            AddWaypoint(Host.IdOf(mapCoord));
    }

    internal void Remove(Vector2i mapCoord)
    {
        if (active)
            RemoveWaypoint(Key(mapCoord));
    }

    #region Routing

    bool Done(int id) => id >= 0 && id < dy.Count && dy.State[id] == (byte)NodeState.Visited;

    bool Known(int id) => id >= 0 && id < dy.Count && (dy.Flags[id] & NodeFlag.Dead) == 0 && seen.Contains(st.Coord[id]);

    void MarkSeen()
    {
        for (var id = 0; id < dy.Count && id < st.Count; id++)
            if ((dy.Flags[id] & (NodeFlag.Live | NodeFlag.FromDisk)) != 0)
                seen.Add(st.Coord[id]);
    }

    bool Navigable(int id)
    {
        var read = id < dy.Count;
        if (read && (dy.Flags[id] & NodeFlag.Dead) != 0)
            return false;
        var hidden = !read || dy.State[id] == (byte)NodeState.Hidden;
        return !hidden || st.BiomeId[id] != "BreachCity";
    }

    bool DeadEnd(int id) => id < st.Count && st.Name[id] == DeadEndName;

    void Recompute(long version)
    {
        var autoRemove = Settings.AutoRemoveCompleted;
        if (version == lastVersion && !routesDirty && autoRemove == lastAutoRemove && steps?.Length == st.Count)
            return;
        lastVersion = version;
        lastAutoRemove = autoRemove;

        MarkSeen();
        BuildRoutes();
        if (autoRemove)
            RemoveCompleted();
        routesDirty = false;
    }

    void BuildRoutes()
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
            if (!Done(id) || !Navigable(id) || DeadEnd(id))
                continue;
            steps[id] = 0;
            queue.Enqueue(id);
        }

        while (queue.TryDequeue(out var id))
        {
            if (DeadEnd(id))
                continue;
            for (var k = st.AdjOffset[id]; k < st.AdjOffset[id + 1] && k < st.AdjEdge.Length; k++)
            {
                var edge = st.AdjEdge[k];
                if (edge >= st.EdgeCount || (st.EdgeA[edge] != id && st.EdgeB[edge] != id))
                    continue;
                var next = st.EdgeA[edge] == id ? st.EdgeB[edge] : st.EdgeA[edge];
                if (next >= count || steps[next] >= 0 || !Navigable(next))
                    continue;
                steps[next] = steps[id] + 1;
                parent[next] = id;
                parentEdge[next] = edge;
                queue.Enqueue(next);
            }
        }
    }

    #endregion

    #region Waypoints

    static readonly Dictionary<string, Waypoint> EmptyWaypoints = [];

    Dictionary<string, Waypoint> LeagueWaypoints
    {
        get
        {
            var key = league ?? Host.GameController.IngameState.ServerData.League;
            if (string.IsNullOrEmpty(key))
                return EmptyWaypoints;
            if (!Settings.Waypoints.TryGetValue(key, out var list))
                Settings.Waypoints[key] = list = [];
            return list;
        }
    }

    static string Key(Vector2i c) => string.Create(CultureInfo.InvariantCulture, $"{c.X},{c.Y}");

    static bool TryCoord(string key, out Vector2i c)
    {
        c = default;
        var comma = key.IndexOf(',');
        if (comma < 0 || !int.TryParse(key.AsSpan(0, comma), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) || !int.TryParse(key.AsSpan(comma + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            return false;
        c = new Vector2i(x, y);
        return true;
    }

    void RemoveCompleted()
    {
        foreach (var key in LeagueWaypoints.Keys.ToList())
        {
            if (!TryCoord(key, out var coord))
                continue;
            var id = Host.IdOf(coord);
            if (Known(id) && Done(id))
                RemoveWaypoint(key);
        }
    }

    void AddWaypoint(int id)
    {
        if (id < 0 || id >= st.Count)
            return;
        var list = LeagueWaypoints;
        var key = Key(st.Coord[id]);
        if (list.ContainsKey(key))
            return;

        list[key] = new Waypoint { Name = NameOf(id), Argb = UnusedColor(list.Values) };
        waypointRevision++;
        routesDirty = true;
    }

    string NameOf(int id) => string.IsNullOrEmpty(st.Name[id]) ? $"Map {st.Coord[id].X},{st.Coord[id].Y}" : st.Name[id];

    void RemoveWaypoint(string key)
    {
        if (!LeagueWaypoints.Remove(key))
            return;
        waypointRevision++;
        routesDirty = true;
    }

    static int UnusedColor(IEnumerable<Waypoint> waypoints)
    {
        var used = waypoints.Select(w => w.Argb).ToHashSet();
        for (var tier = 0; tier < 32; tier++)
        {
            var offset = tier * 0.618f % 1;
            var saturation = tier % 2 == 0 ? 0.85f : 0.6f;
            var value = tier / 2 % 2 == 0 ? 1f : 0.8f;
            var free = Enumerable.Range(0, 8).Select(i => HsvArgb((i + offset) / 8, saturation, value)).Where(c => !used.Contains(c)).ToList();
            if (free.Count > 0)
                return free[Random.Shared.Next(free.Count)];
        }

        return HsvArgb(Random.Shared.NextSingle(), 0.8f, 1f);
    }

    static int HsvArgb(float hue, float saturation, float value)
    {
        float r = 0, g = 0, b = 0;
        ImGui.ColorConvertHSVtoRGB(hue, saturation, value, ref r, ref g, ref b);
        return System.Drawing.Color.FromArgb((int)(r * 255), (int)(g * 255), (int)(b * 255)).ToArgb();
    }

    #endregion

    #region Input

    void HandleInput(in ModuleFrame f)
    {
        if (!active || ImGui.GetIO().WantTextInput)
            return;
        var add = Settings.AddHotkey.PressedOnce();
        var delete = Settings.DeleteHotkey.PressedOnce();
        if (!(add || delete) || ImGui.GetIO().WantCaptureMouse)
            return;

        var id = NodeAtCursor(f);
        if (id < 0)
            return;
        if (add)
            AddWaypoint(id);
        if (delete)
            RemoveWaypoint(Key(st.Coord[id]));
    }

    int NodeAtCursor(in ModuleFrame f)
    {
        var screen = f.Screen;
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

    #endregion

    #region Draw

    const float LabelRounding = 5;
    static readonly Vector2 LabelPadding = new(5, 2);
    static readonly uint LabelBackground = Color.FromArgb(180, 0, 0, 0).ToImgui();
    static readonly uint WhiteColor = Color.White.ToImgui();
    static readonly uint BlackColor = Color.Black.ToImgui();

    readonly record struct Shown(Waypoint Waypoint, int Id, Vector2 Screen);

    sealed class LabelText
    {
        public string Name, Marker, Arrow;
        public int Steps = int.MinValue;
    }

    readonly List<Shown> shown = [];
    readonly Dictionary<Waypoint, LabelText> labels = [];
    int labelRevision = -1;
    Camera.CameraSnapshot camera;
    Vector2 windowSize;

    public override void Render(in ModuleFrame f)
    {
        st = f.Static ?? StaticAtlas.Empty;
        dy = f.Dyn ?? DynAtlas.Empty;
        if (!f.AtlasVisible || f.Camera == null || f.Window.X <= 0 || f.Window.Y <= 0)
            return;

        HandleInput(f);

        if (steps == null || parent == null || parentEdge == null || f.Screen.Length < st.Count || dy.Count == 0)
            return;

        camera = f.Camera;
        windowSize = f.Window;

        if (labelRevision != waypointRevision)
        {
            labels.Clear();
            labelRevision = waypointRevision;
        }

        shown.Clear();
        foreach (var (key, waypoint) in LeagueWaypoints)
        {
            if (!waypoint.Show || !TryCoord(key, out var coord))
                continue;
            var id = Host.IdOf(coord);
            if (Placed(id))
                shown.Add(new Shown(waypoint, id, f.Screen[id]));
        }

        var drawList = ImGui.GetBackgroundDrawList();
        if (Settings.ShowWaypoints && Settings.ShowPaths)
            DrawPaths(f, drawList);
        if (Settings.ShowWaypoints)
            DrawMarkers(drawList);
        if (Settings.ShowArrows)
            DrawArrows(drawList);
    }

    bool Placed(int id) => id >= 0 && id < dy.Count && id < st.Count && (dy.Flags[id] & (NodeFlag.HasPos | NodeFlag.Dead)) == NodeFlag.HasPos;

    int StepsOf(int id) => steps != null && id >= 0 && id < steps.Length ? steps[id] : -1;

    bool OnScreen(Vector2 min, Vector2 max) => max.X >= 0 && max.Y >= 0 && min.X <= windowSize.X && min.Y <= windowSize.Y;

    LabelText LabelOf(Waypoint waypoint, int id)
    {
        var count = StepsOf(id);
        if (!labels.TryGetValue(waypoint, out var label))
            labels[waypoint] = label = new LabelText();
        if (label.Steps == count && label.Name == waypoint.Name)
            return label;
        label.Steps = count;
        label.Name = waypoint.Name;
        label.Marker = count < 0 ? waypoint.Name : $"{waypoint.Name} ({count} steps)";
        label.Arrow = count < 0 ? waypoint.Name : $"{waypoint.Name} ({count})";
        return label;
    }

    static void DrawLabel(ImDrawListPtr drawList, string text, Vector2 center, uint color, uint background)
    {
        var size = ImGui.CalcTextSize(text) + LabelPadding * 2;
        var min = center - size / 2;
        min = new Vector2(MathF.Round(min.X), MathF.Round(min.Y));
        drawList.AddRectFilled(min, min + size, background, LabelRounding);
        drawList.AddText(min + LabelPadding, color, text);
    }

    #endregion

    #region Paths

    const int CurvePointCount = 25;
    const float OutlineExtraWidth = 2;

    readonly List<int> route = [];
    readonly Vector2[] pathPoints = new Vector2[CurvePointCount];

    void DrawPaths(in ModuleFrame f, ImDrawListPtr drawList)
    {
        foreach (var item in shown)
        {
            var target = item.Id;
            if (StepsOf(target) <= 0)
                continue;

            route.Clear();
            for (var id = target; id >= 0 && id < parent.Length && route.Count <= parent.Length; id = parent[id])
                route.Add(id);

            var color = Color.FromArgb(item.Waypoint.Argb);
            var fill = color.ToImgui();
            var outline = Color.FromArgb(color.A, color.R / 4, color.G / 4, color.B / 4).ToImgui();
            var arc = 0f;

            for (var i = route.Count - 1; i > 0; i--)
            {
                var from = route[i];
                var to = route[i - 1];
                if (!Placed(from) || !Placed(to) || from >= f.Screen.Length || to >= f.Screen.Length || to >= parentEdge.Length)
                    continue;

                var count = SegmentPoints(f, from, to, parentEdge[to]);
                for (var k = 0; k < count - 1; k++)
                    arc = DrawPiece(drawList, pathPoints[k], pathPoints[k + 1], arc, fill, outline);
            }
        }
    }

    int SegmentPoints(in ModuleFrame f, int from, int to, int edge)
    {
        var start = f.Screen[from];
        var offset = edge >= 0 && edge < st.EdgeCurveOffset.Length ? st.EdgeCurveOffset[edge] : -1;
        if (offset < 0 || offset + CurvePointCount > st.CurvePoints.Length)
        {
            pathPoints[0] = start;
            pathPoints[1] = f.Screen[to];
            return 2;
        }

        for (var k = 0; k < CurvePointCount; k++)
            pathPoints[k] = camera.WorldToScreen(st.CurvePoints[offset + k]);
        if (Vector2.DistanceSquared(pathPoints[0], start) > Vector2.DistanceSquared(pathPoints[CurvePointCount - 1], start))
            Array.Reverse(pathPoints);
        return CurvePointCount;
    }

    float DrawPiece(ImDrawListPtr drawList, Vector2 a, Vector2 b, float arc, uint fill, uint outline)
    {
        var length = Vector2.Distance(a, b);
        var end = arc + length;
        var min = Vector2.Min(a, b);
        var max = Vector2.Max(a, b);
        if (length <= 0.01f || !OnScreen(min, max) || Host.Excluded(min.X, min.Y, max.X, max.Y))
            return end;

        var width = Settings.LineWidth;
        var dash = Settings.DashLength;
        if (dash < 1)
        {
            drawList.AddLine(a, b, outline, width + OutlineExtraWidth);
            drawList.AddLine(a, b, fill, width);
            return end;
        }

        var period = dash + Settings.DashGap;
        var direction = (b - a) / length;
        for (var at = MathF.Floor(arc / period) * period; at < end; at += period)
        {
            var on = MathF.Max(at, arc) - arc;
            var off = MathF.Min(at + dash, end) - arc;
            if (off <= on)
                continue;
            drawList.AddLine(a + direction * on, a + direction * off, outline, width + OutlineExtraWidth);
            drawList.AddLine(a + direction * on, a + direction * off, fill, width);
        }

        return end;
    }

    #endregion

    #region Markers

    const float MarkerHalfWidth = 16, MarkerHeight = 24, MarkerGap = 8, MarkerFallbackLift = 24, MarkerLabelGap = 4;

    void DrawMarkers(ImDrawListPtr drawList)
    {
        foreach (var item in shown)
        {
            var node = item.Screen;
            if (!OnScreen(node, node))
                continue;

            var tip = new Vector2(node.X, (Host.IconTop(st.Coord[item.Id]) ?? node.Y - MarkerFallbackLift) - MarkerGap);
            var top = tip.Y - MarkerHeight;
            var labelY = top - MarkerLabelGap - ImGui.GetTextLineHeight() / 2 - LabelPadding.Y;
            var text = LabelOf(item.Waypoint, item.Id).Marker;
            var half = (ImGui.CalcTextSize(text) + LabelPadding * 2) / 2;
            var left = MathF.Min(tip.X - MarkerHalfWidth, tip.X - half.X);
            var right = MathF.Max(tip.X + MarkerHalfWidth, tip.X + half.X);
            if (Host.ExcludedByUi(left, labelY - half.Y, right, tip.Y))
                continue;
            drawList.AddTriangleFilled(new Vector2(tip.X - MarkerHalfWidth, top), new Vector2(tip.X + MarkerHalfWidth, top), tip, Color.FromArgb(item.Waypoint.Argb).ToImgui());
            DrawLabel(drawList, text, new Vector2(tip.X, labelY), WhiteColor, LabelBackground);
        }
    }

    #endregion

    #region Arrows

    const float ArrowHalfSize = 32, ArrowReach = 0.80f, ArrowLabelInset = 0.10f, ArrowOutlineWidth = 2;
    static readonly uint ArrowOutline = Color.FromArgb(220, 0, 0, 0).ToImgui();

    void DrawArrows(ImDrawListPtr drawList)
    {
        var center = windowSize / 2;
        var min = Settings.ArrowMinDistance;

        foreach (var item in shown)
        {
            var node = item.Screen;
            if (Vector2.Distance(node, center) <= min)
                continue;

            var position = Vector2.Lerp(center, Vector2.Clamp(node, Vector2.Zero, windowSize), ArrowReach);
            var direction = node - center;
            var rotation = Matrix3x2.CreateRotation(MathF.Atan2(direction.Y, direction.X) + MathF.PI / 2);
            var tip = position + Vector2.Transform(new Vector2(0, -ArrowHalfSize), rotation);
            var right = position + Vector2.Transform(new Vector2(ArrowHalfSize, ArrowHalfSize * 0.75f), rotation);
            var notch = position + Vector2.Transform(new Vector2(0, ArrowHalfSize * 0.25f), rotation);
            var left = position + Vector2.Transform(new Vector2(-ArrowHalfSize, ArrowHalfSize * 0.75f), rotation);
            var color = Color.FromArgb(255, Color.FromArgb(item.Waypoint.Argb)).ToImgui();

            drawList.AddQuadFilled(tip, right, notch, left, color);
            drawList.AddQuad(tip, right, notch, left, ArrowOutline, ArrowOutlineWidth);

            var labelAt = Vector2.Lerp(position, center, ArrowLabelInset);
            var text = LabelOf(item.Waypoint, item.Id).Arrow;
            if (Settings.InvertArrowLabels)
                DrawLabel(drawList, text, labelAt, BlackColor, color);
            else
                DrawLabel(drawList, text, labelAt, color, LabelBackground);
        }
    }

    #endregion

    #region Settings Tabs

    const float MinTableHeight = 120;

    public override void DrawSettings() => TabBar("wpSettings",
        ("General", DrawGeneral),
        ("Waypoints", DrawWaypointsSettings));

    void DrawGeneral()
    {
        var s = Settings;
        ImGui.Checkbox("Show waypoints", ref s.ShowWaypoints);
        ImGui.Checkbox("Show arrows", ref s.ShowArrows);
        ImGui.Checkbox("Invert arrow label colours", ref s.InvertArrowLabels);
        ImGui.Checkbox("Show paths", ref s.ShowPaths);
        ImGui.SliderFloat("Line width", ref s.LineWidth, 1, 24);
        ImGui.SliderFloat("Dash length", ref s.DashLength, 0, 80);
        ImGui.SliderFloat("Dash gap", ref s.DashGap, 0, 60);
        ImGui.SliderFloat("Arrow min distance", ref s.ArrowMinDistance, 50, 1500);
        ImGui.Checkbox("Auto-remove completed", ref s.AutoRemoveCompleted);
        Hotkey("Add waypoint", "wp_add", s.AddHotkey);
        Hotkey("Delete waypoint", "wp_delete", s.DeleteHotkey);
    }

    static void Hotkey(string label, string id, HotkeyNodeV2 node)
    {
        var v = node.Value;
        var face = v.Key != Keys.None ? (v.Win ? "Win+" : "") + v.Key : v.ControllerKey.ToString();
        node.DrawPickerButton($"{face}##hk_{id}");
        ImGui.SameLine();
        ImGui.TextUnformatted(label);
    }

    void DrawWaypointsSettings()
    {
        if (Host.cache.Version == 0)
        {
            ImGui.TextUnformatted("ExileMapsLite has no data");
            return;
        }

        TabBar("wpTabs",
            ("List", DrawWaypointTab),
            ("Maps", DrawMapsTab));
    }

    static readonly IComparable BoxedFalse = false, BoxedTrue = true;

    static float TableHeight() => MathF.Max(MinTableHeight, ImGui.GetContentRegionAvail().Y);

    static void ColoredCell(string text, Color color)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color.ToImgui());
        CellText(text);
        ImGui.PopStyleColor();
    }

    static void StepsCell(int count)
    {
        if (count < 0)
            CellText("-");
        else
            ColoredCell(count.ToString(), count <= 3 ? Color.LimeGreen : count <= 7 ? Color.Yellow : Color.Red);
    }

    #endregion

    #region Waypoint Tab

    record WaypointRow(string Key, Waypoint Waypoint, int Id);

    readonly List<WaypointRow> waypointRows = [];
    TableColumn<WaypointRow>[] waypointColumns;
    string waypointSearch = "", pendingDelete;

    void DrawWaypointTab()
    {
        if (ImGui.Button("Clear All"))
            foreach (var key in LeagueWaypoints.Keys.ToList())
                RemoveWaypoint(key);

        waypointRows.Clear();
        foreach (var (key, waypoint) in LeagueWaypoints)
            waypointRows.Add(new WaypointRow(key, waypoint, TryCoord(key, out var coord) ? Host.IdOf(coord) : -1));

        waypointColumns ??=
        [
            new() { Header = "Show", Width = 45, Draw = (row, _) => { ImGui.PushID(row.Key); ShowCell(row.Waypoint); ImGui.PopID(); } },
            new() { Header = "Name", SortKey = row => row.Waypoint.Name, Draw = (row, _) => { ImGui.PushID(row.Key); NameCell(row.Waypoint); ImGui.PopID(); } },
            new() { Header = "Status", Width = 95, SortKey = row => Status(row.Id).Text, Draw = (row, _) => StatusCell(row.Id) },
            new() { Header = "Steps", Width = 50, SortKey = row => StepsOf(row.Id) < 0 ? int.MaxValue : StepsOf(row.Id), Draw = (row, _) => StepsCell(StepsOf(row.Id)) },
            new() { Header = "Colour", Width = 55, Draw = (row, _) => { ImGui.PushID(row.Key); ColorCell(row.Waypoint); ImGui.PopID(); } },
            new() { Header = "", Width = 40, Draw = (row, _) => { ImGui.PushID(row.Key); if (ImGui.Button("Del")) pendingDelete = row.Key; ImGui.PopID(); } },
        ];

        pendingDelete = null;
        DrawTable("waypoints", waypointRows, waypointColumns, ref waypointSearch, null, TableHeight());
        if (pendingDelete != null)
            RemoveWaypoint(pendingDelete);
    }

    void ShowCell(Waypoint waypoint)
    {
        var show = waypoint.Show;
        if (!ImGui.Checkbox("##show", ref show))
            return;
        waypoint.Show = show;
        routesDirty = true;
    }

    static void NameCell(Waypoint waypoint)
    {
        var name = waypoint.Name ?? "";
        ImGui.SetNextItemWidth(-1);
        if (!ImGui.InputText("##name", ref name, 32))
            return;
        waypoint.Name = name;
    }

    static void ColorCell(Waypoint waypoint)
    {
        var color = ImGui.ColorConvertU32ToFloat4(Color.FromArgb(waypoint.Argb).ToImgui());
        if (!ImGui.ColorEdit4("##color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf))
            return;
        var bytes = color * 255;
        waypoint.Argb = Color.FromArgb((int)MathF.Round(bytes.W), (int)MathF.Round(bytes.X), (int)MathF.Round(bytes.Y), (int)MathF.Round(bytes.Z)).ToArgb();
    }

    bool IsUnlocked(int id) => id >= 0 && id < dy.Count && dy.State[id] == (byte)NodeState.Unlocked;

    (string Text, Color Color) Status(int id)
    {
        if (!Known(id))
            return ("Unknown", Color.Gray);
        if (Done(id))
            return ("Complete", Color.LimeGreen);
        if (StepsOf(id) < 0)
            return ("Inaccessible", Color.OrangeRed);
        if (IsUnlocked(id))
            return ("Incomplete", Color.Gold);
        return ("Locked", Color.SandyBrown);
    }

    void StatusCell(int id)
    {
        var status = Status(id);
        ColoredCell(status.Text, status.Color);
    }

    #endregion

    #region Maps Tab

    record MapRow(int Id, string Key, string Name, string Content, string Search, int Steps, bool Unlocked, IComparable StepsKey, IComparable UnlockedKey, IComparable MarkedKey)
    {
        public IComparable NameKey, ContentKey;
    }

    readonly List<MapRow> mapRows = [];
    TableColumn<MapRow>[] mapColumns;
    (string, long, int, int) mapRowsBuilt;
    int maxSteps;
    string mapSearch = "";

    void DrawMapsTab()
    {
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Max steps", ref maxSteps))
            maxSteps = Math.Max(0, maxSteps);

        var wanted = (league, lastVersion, waypointRevision, maxSteps);
        if (wanted != mapRowsBuilt)
        {
            mapRowsBuilt = wanted;
            BuildMapRows();
        }

        mapColumns ??=
        [
            new() { Header = "Map Name", Width = 190, SortKey = row => row.NameKey, Draw = (row, _) => CellText(row.Name) },
            new() { Header = "Content", SortKey = row => row.ContentKey, Draw = (row, _) => CellText(row.Content) },
            new() { Header = "Steps", Width = 50, SortKey = row => row.StepsKey, Draw = (row, _) => StepsCell(row.Steps) },
            new() { Header = "Unlocked", Width = 70, SortKey = row => row.UnlockedKey, Draw = (row, _) => UnlockedCell(row.Unlocked) },
            new() { Header = "Waypoint", Width = 70, SortKey = row => row.MarkedKey, Draw = (row, _) => { ImGui.PushID(row.Key); WaypointCell(row); ImGui.PopID(); } },
        ];

        DrawTable("maps", mapRows, mapColumns, ref mapSearch, row => row.Search, TableHeight());
    }

    void BuildMapRows()
    {
        mapRows.Clear();
        var waypoints = LeagueWaypoints;
        for (var id = 0; id < dy.Count && id < st.Count; id++)
        {
            if (!Known(id) || Done(id) || (dy.Flags[id] & NodeFlag.Ghost) != 0)
                continue;
            var count = StepsOf(id);
            if (maxSteps > 0 && (count < 0 || count > maxSteps))
                continue;

            var name = NameOf(id);
            var content = ContentOf(id);
            var key = Key(st.Coord[id]);
            var unlocked = IsUnlocked(id);
            mapRows.Add(new MapRow(id, key, name, content, $"{name}\n{content}\n{st.BiomeId[id]}", count, unlocked, count < 0 ? int.MaxValue : count, unlocked ? BoxedTrue : BoxedFalse, waypoints.ContainsKey(key) ? BoxedTrue : BoxedFalse));
        }

        mapRows.Sort((a, b) =>
        {
            var order = (a.Steps < 0 ? int.MaxValue : a.Steps).CompareTo(b.Steps < 0 ? int.MaxValue : b.Steps);
            return order != 0 ? order : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        var nameRanks = Ranks(mapRows.Select(row => row.Name));
        var contentRanks = Ranks(mapRows.Select(row => row.Content));
        foreach (var row in mapRows)
        {
            row.NameKey = nameRanks[row.Name];
            row.ContentKey = contentRanks[row.Content];
        }
    }

    static Dictionary<string, IComparable> Ranks(IEnumerable<string> texts) => texts.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select((text, rank) => (Text: text, Rank: (IComparable)rank)).ToDictionary(p => p.Text, p => p.Rank, StringComparer.OrdinalIgnoreCase);

    string ContentOf(int id)
    {
        var names = new List<string>();
        for (var k = dy.ContentOffset[id]; k < dy.ContentOffset[id + 1] && k < dy.ContentId.Length; k++)
        {
            var content = dy.ContentId[k];
            if (content < ContentNames.ById.Length && !string.IsNullOrEmpty(ContentNames.ById[content]))
                names.Add(ContentNames.ById[content]);
        }

        return string.Join(", ", names);
    }

    static void UnlockedCell(bool unlocked)
    {
        ImGui.BeginDisabled();
        ImGui.Checkbox("##unlocked", ref unlocked);
        ImGui.EndDisabled();
    }

    void WaypointCell(MapRow row)
    {
        var marked = LeagueWaypoints.ContainsKey(row.Key);
        if (ImGui.Checkbox("##waypoint", ref marked))
        {
            if (marked)
                AddWaypoint(row.Id);
            else
                RemoveWaypoint(row.Key);
        }

    }

    #endregion
}
