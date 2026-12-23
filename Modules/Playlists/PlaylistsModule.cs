using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;
using Color = System.Drawing.Color;

namespace ExileMapsLite;

internal sealed partial class PlaylistsModule : AtlasModule, ISearchSource
{
    internal enum StopStatus { Pending, Complete, Unknown, Unreachable, Locked }

    internal sealed class Leg
    {
        public int[] Nodes, Edges;
        public int Cost;
        public int Stop;
    }

    internal sealed class PlaylistRoute
    {
        public readonly List<Leg> Legs = [];
        public int[] StopIds = [];
        public StopStatus[] Status = [];
        public int[] StopCost = [];
        public string ArrowLabel = "";
    }

    StaticAtlas st = StaticAtlas.Empty;
    DynAtlas dy = DynAtlas.Empty;
    long lastVersion;
    int lastRevision = -1;
    bool lastAutoRemove, routesDirty;
    int lastLockRevision = -1;
    string league;
    bool active;
    internal int revision;
    readonly Action addChanged, removeChanged;

    PlaylistsSettings Settings => Host.Settings.Playlists;

    public PlaylistsModule(ExileMapsLite host) : base(host)
    {
        Input.RegisterKey(Settings.AddHotkey.Value);
        Input.RegisterKey(Settings.RemoveHotkey.Value);
        addChanged = () => Input.RegisterKey(Settings.AddHotkey.Value);
        removeChanged = () => Input.RegisterKey(Settings.RemoveHotkey.Value);
        Settings.AddHotkey.OnValueChanged += addChanged;
        Settings.RemoveHotkey.OnValueChanged += removeChanged;
    }

    public override void Dispose()
    {
        Settings.AddHotkey.OnValueChanged -= addChanged;
        Settings.RemoveHotkey.OnValueChanged -= removeChanged;
    }

    public override void Tick(in ModuleFrame f)
    {
        st = f.Static ?? StaticAtlas.Empty;
        dy = f.Dyn ?? DynAtlas.Empty;
        long version = Host.cache.Version;
        if (version == 0)
        {
            active = false;
            DropRoutes();
            return;
        }

        var current = Host.GameController.IngameState.ServerData.League;
        var bound = Host.BoundLeague;
        active = !string.IsNullOrEmpty(current) && !string.IsNullOrEmpty(bound) && bound == current;
        if (!active)
        {
            DropRoutes();
            return;
        }

        if (league != current)
        {
            routesDirty = true;
            league = current;
        }

        if (!ReferenceEquals(st, Host.cache.Static) || !ReferenceEquals(dy, Host.cache.Dyn))
            return;

        Recompute(version);
    }

    public int SearchRevision => HashCode.Combine(active, league, revision);

    public void AddSearchText(int nodeId, SearchSink sink)
    {
        if (!active || (uint)nodeId >= (uint)st.Count || league == null || !Settings.Leagues.TryGetValue(league, out var data))
            return;
        var coord = st.Coord[nodeId];
        foreach (var p in data.Lists)
            foreach (var s in p.Stops)
                if (s.X == coord.X && s.Y == coord.Y)
                {
                    sink.Add(SearchField.List, p.Name);
                    break;
                }
    }

    public bool SearchUnread(int nodeId) => false;

    void DropRoutes()
    {
        routes.Clear();
        lastVersion = 0;
        lastRevision = -1;
    }

    #region Routing

    readonly Dictionary<Playlist, PlaylistRoute> routes = [];
    readonly AtlasRouting.PathFinder finder = new();
    readonly List<int> pathNodes = [], pathEdges = [];

    internal bool TryGetRoute(Playlist p, out PlaylistRoute route) => routes.TryGetValue(p, out route);

    void Recompute(long version)
    {
        var autoRemove = Settings.AutoRemoveCompleted;
        var lockRevision = Host.locks.Revision;
        if (version == lastVersion && revision == lastRevision && autoRemove == lastAutoRemove && lockRevision == lastLockRevision && !routesDirty)
            return;

        if (autoRemove)
            RemoveCompleted();

        lastVersion = version;
        lastRevision = revision;
        lastAutoRemove = autoRemove;
        lastLockRevision = lockRevision;
        routesDirty = false;

        routes.Clear();
        foreach (var p in LeagueData.Lists)
            routes[p] = BuildRoute(p);
    }

    void RemoveCompleted()
    {
        foreach (var p in LeagueData.Lists)
        {
            var removed = p.Stops.RemoveAll(s => AtlasRouting.Completed(st, dy, Host.IdOf(new Vector2i(s.X, s.Y))));
            if (removed > 0)
                revision++;
        }
    }

    bool IsUnknown(int id) => id < 0 || id >= st.Count || (id < dy.Count && (dy.Flags[id] & NodeFlag.Dead) != 0);

    bool[] BuildSources()
    {
        var sources = new bool[st.Count];
        for (var id = 0; id < st.Count; id++)
            sources[id] = AtlasRouting.Done(dy, id) && AtlasRouting.Navigable(st, dy, id) && !AtlasRouting.DeadEnd(st, id) && !AtlasRouting.Locked(Host.locks, id);
        return sources;
    }

    void GrowSources(bool[] sources, List<int> nodes)
    {
        foreach (var n in nodes)
            if (n >= 0 && n < sources.Length && !AtlasRouting.DeadEnd(st, n) && !AtlasRouting.Locked(Host.locks, n))
                sources[n] = true;
    }

    string NameOf(int id) => string.IsNullOrEmpty(st.Name[id]) ? $"Map {st.Coord[id].X},{st.Coord[id].Y}" : st.Name[id];

    PlaylistRoute BuildRoute(Playlist p)
    {
        var count = p.Stops.Count;
        var route = new PlaylistRoute { StopIds = new int[count], Status = new StopStatus[count], StopCost = new int[count] };
        var sources = BuildSources();

        for (var i = 0; i < count; i++)
        {
            route.StopCost[i] = -1;
            var id = Host.IdOf(new Vector2i(p.Stops[i].X, p.Stops[i].Y));
            route.StopIds[i] = id;
            if (IsUnknown(id))
            {
                route.Status[i] = StopStatus.Unknown;
                continue;
            }

            if (AtlasRouting.Completed(st, dy, id))
            {
                route.Status[i] = StopStatus.Complete;
                continue;
            }

            if (AtlasRouting.Locked(Host.locks, id))
            {
                route.Status[i] = StopStatus.Locked;
                continue;
            }

            if (!finder.Find(st, dy, Host.locks, sources, id, pathNodes, pathEdges, out var cost))
            {
                route.Status[i] = StopStatus.Unreachable;
                continue;
            }

            route.Status[i] = StopStatus.Pending;
            route.StopCost[i] = cost;
            route.Legs.Add(new Leg { Nodes = [.. pathNodes], Edges = [.. pathEdges], Cost = cost, Stop = i });
            GrowSources(sources, pathNodes);
        }

        if (route.Legs.Count > 0)
        {
            var next = route.Legs[0];
            route.ArrowLabel = $"{p.Name}: {NameOf(route.StopIds[next.Stop])} ({next.Cost})";
        }

        return route;
    }

    #endregion

    #region Optimize

    internal void Optimize(Playlist p)
    {
        if (!active || st.Count == 0 || p.Stops.Count < 2)
            return;

        var count = p.Stops.Count;
        var ids = new int[count];
        var byId = new Dictionary<int, int>();
        var placed = new bool[count];
        var order = new List<PlaylistStop>(count);
        for (var i = 0; i < count; i++)
        {
            ids[i] = Host.IdOf(new Vector2i(p.Stops[i].X, p.Stops[i].Y));
            if (IsUnknown(ids[i]))
                continue;
            if (AtlasRouting.Completed(st, dy, ids[i]))
            {
                order.Add(p.Stops[i]);
                placed[i] = true;
                continue;
            }

            if (AtlasRouting.Locked(Host.locks, ids[i]))
                continue;

            byId.TryAdd(ids[i], i);
        }

        var sources = BuildSources();
        var targets = new bool[st.Count];
        foreach (var id in byId.Keys)
            targets[id] = true;

        while (byId.Count > 0 && finder.Find(st, dy, Host.locks, sources, targets, pathNodes, pathEdges, out _, out var reached))
        {
            var index = byId[reached];
            order.Add(p.Stops[index]);
            placed[index] = true;
            byId.Remove(reached);
            targets[reached] = false;
            GrowSources(sources, pathNodes);
        }

        for (var i = 0; i < count; i++)
            if (!placed[i])
                order.Add(p.Stops[i]);

        p.Stops = order;
        revision++;
    }

    #endregion

    #region Playlists

    static readonly LeaguePlaylists EmptyLeague = new();

    LeaguePlaylists LeagueData
    {
        get
        {
            var key = league ?? Host.GameController.IngameState.ServerData.League;
            if (string.IsNullOrEmpty(key))
                return EmptyLeague;
            if (!Settings.Leagues.TryGetValue(key, out var data))
                Settings.Leagues[key] = data = new LeaguePlaylists();
            return data;
        }
    }

    internal bool IsActive => active;

    internal List<Playlist> Lists => LeagueData.Lists;

    internal Playlist ActivePlaylist
    {
        get
        {
            var data = LeagueData;
            return data.Lists.Find(p => p.Id == data.ActiveId);
        }
    }

    internal void SetActive(Playlist p)
    {
        if (!active)
            return;
        LeagueData.ActiveId = p?.Id;
    }

    internal Playlist NewPlaylist()
    {
        if (!active)
            return null;
        var data = LeagueData;
        var n = data.Lists.Count + 1;
        while (data.Lists.Exists(l => l.Name == $"Playlist {n}"))
            n++;
        var p = new Playlist { Id = Guid.NewGuid().ToString("N"), Name = $"Playlist {n}", Argb = UnusedColor(data.Lists) };
        data.Lists.Add(p);
        data.ActiveId = p.Id;
        revision++;
        return p;
    }

    internal void Rename(Playlist p, string name)
    {
        if (!active || p == null)
            return;
        p.Name = name;
        revision++;
    }

    internal void DeletePlaylist(Playlist p)
    {
        if (!active)
            return;
        var data = LeagueData;
        if (!data.Lists.Remove(p))
            return;
        if (data.ActiveId == p.Id)
            data.ActiveId = data.Lists.Count > 0 ? data.Lists[0].Id : null;
        revision++;
    }

    internal void AddStop(Playlist p, int id)
    {
        if (!active || p == null || id < 0 || id >= st.Count || IsUnknown(id))
            return;
        var coord = st.Coord[id];
        if (p.Stops.Exists(s => s.X == coord.X && s.Y == coord.Y))
            return;
        p.Stops.Add(new PlaylistStop { X = coord.X, Y = coord.Y });
        revision++;
    }

    internal void RemoveStop(Playlist p, int index)
    {
        if (!active || p == null || index < 0 || index >= p.Stops.Count)
            return;
        p.Stops.RemoveAt(index);
        revision++;
    }

    internal void MoveStop(Playlist p, int index, int delta)
    {
        if (!active || p == null)
            return;
        var to = index + delta;
        if (index < 0 || index >= p.Stops.Count || to < 0 || to >= p.Stops.Count || to == index)
            return;
        (p.Stops[index], p.Stops[to]) = (p.Stops[to], p.Stops[index]);
        revision++;
    }

    static int UnusedColor(IEnumerable<Playlist> lists)
    {
        var used = lists.Select(l => l.Argb).ToHashSet();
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
        var remove = Settings.RemoveHotkey.PressedOnce();
        if (!(add || remove) || ImGui.GetIO().WantCaptureMouse)
            return;

        var id = AtlasRouting.NodeAtCursor(st, dy, f.Screen);
        if (id < 0)
            return;

        if (add)
            AddStop(ActivePlaylist ?? NewPlaylist(), id);
        if (remove)
        {
            var p = ActivePlaylist;
            if (p != null)
            {
                var coord = st.Coord[id];
                RemoveStop(p, p.Stops.FindIndex(s => s.X == coord.X && s.Y == coord.Y));
            }
        }
    }

    #endregion

    #region Settings Tabs

    public override void DrawSettings() => ModuleWidgets.TabBar("plSettings",
        ("General", DrawGeneral),
        ("Playlists", DrawPlaylistsTab));

    void DrawGeneral()
    {
        var s = Settings;
        ImGui.Checkbox("Show playlists", ref s.ShowPlaylists);
        ImGui.Checkbox("Show paths", ref s.ShowPaths);
        ImGui.Checkbox("Show numbers", ref s.ShowNumbers);
        ImGui.Checkbox("Show arrow", ref s.ShowArrow);
        ImGui.Checkbox("Auto-remove completed", ref s.AutoRemoveCompleted);
        ImGui.SliderFloat("Line width", ref s.LineWidth, 1, 24);
        ImGui.SliderFloat("Arrow min distance", ref s.ArrowMinDistance, 50, 1500);
        ModuleWidgets.Hotkey("Add to playlist", "pl_add", s.AddHotkey);
        ModuleWidgets.Hotkey("Remove from playlist", "pl_remove", s.RemoveHotkey);
    }

    void DrawPlaylistsTab()
    {
        if (Host.cache.Version == 0)
        {
            ImGui.TextUnformatted("ExileMapsLite has no data");
            return;
        }

        if (!active)
        {
            ImGui.TextUnformatted("Playlists inactive");
            return;
        }

        var lists = LeagueData.Lists;
        var current = ActivePlaylist;

        ImGui.SetNextItemWidth(200);
        if (ImGui.BeginCombo("##playlist", current?.Name ?? ""))
        {
            for (var i = 0; i < lists.Count; i++)
            {
                ImGui.PushID(i);
                if (ImGui.Selectable(lists[i].Name ?? "", lists[i] == current))
                    SetActive(lists[i]);
                ImGui.PopID();
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("New"))
            NewPlaylist();
        ImGui.SameLine();
        if (ImGui.Button("Delete") && current != null)
            DeletePlaylist(current);

        current = ActivePlaylist;
        if (current == null)
            return;

        var show = current.Show;
        if (ImGui.Checkbox("Show##plShow", ref show))
        {
            current.Show = show;
            revision++;
        }

        ImGui.SameLine();
        var color = ImGui.ColorConvertU32ToFloat4(Color.FromArgb(current.Argb).ToImgui());
        if (ImGui.ColorEdit4("##plColor", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha))
        {
            var bytes = color * 255;
            current.Argb = Color.FromArgb(255, (int)MathF.Round(bytes.X), (int)MathF.Round(bytes.Y), (int)MathF.Round(bytes.Z)).ToArgb();
        }

        ImGui.SameLine();
        var name = current.Name ?? "";
        ImGui.SetNextItemWidth(200);
        if (ImGui.InputText("##plName", ref name, 32))
        {
            current.Name = name;
            revision++;
        }

        if (ImGui.Button("Optimize"))
            Optimize(current);
        ImGui.SameLine();
        if (ImGui.Button("Clear") && current.Stops.Count > 0)
        {
            current.Stops.Clear();
            revision++;
        }

        DrawStopTable(current);
    }

    void DrawStopTable(Playlist playlist)
    {
        TryGetRoute(playlist, out var route);
        var height = MathF.Max(120, ImGui.GetContentRegionAvail().Y);
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("##plStops", 7, flags, new Vector2(0, height)))
            return;

        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("Steps", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        var moveIndex = -1;
        var moveDelta = 0;
        var deleteIndex = -1;
        for (var i = 0; i < playlist.Stops.Count; i++)
        {
            ImGui.PushID(i);
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ModuleWidgets.CellText((i + 1).ToString());

            var known = route != null && i < route.StopIds.Length;
            var id = known ? route.StopIds[i] : -1;
            ImGui.TableNextColumn();
            ModuleWidgets.CellText(id >= 0 && id < st.Count ? NameOf(id) : $"Map {playlist.Stops[i].X},{playlist.Stops[i].Y}");

            ImGui.TableNextColumn();
            if (known)
            {
                var (text, color) = route.Status[i] switch
                {
                    StopStatus.Pending => ("Pending", Color.Gold),
                    StopStatus.Complete => ("Complete", Color.LimeGreen),
                    StopStatus.Unknown => ("Unknown", Color.Gray),
                    StopStatus.Locked => ("Locked", Color.Orange),
                    _ => ("Unreachable", Color.OrangeRed),
                };
                ImGui.PushStyleColor(ImGuiCol.Text, color.ToImgui());
                ModuleWidgets.CellText(text);
                ImGui.PopStyleColor();
            }

            ImGui.TableNextColumn();
            ModuleWidgets.CellText(known && route.StopCost[i] >= 0 ? route.StopCost[i].ToString() : "-");

            ImGui.TableNextColumn();
            if (ImGui.Button("^"))
            {
                moveIndex = i;
                moveDelta = -1;
            }

            ImGui.TableNextColumn();
            if (ImGui.Button("v"))
            {
                moveIndex = i;
                moveDelta = 1;
            }

            ImGui.TableNextColumn();
            if (ImGui.Button("X"))
                deleteIndex = i;

            ImGui.PopID();
        }

        ImGui.EndTable();

        if (moveIndex >= 0)
            MoveStop(playlist, moveIndex, moveDelta);
        else if (deleteIndex >= 0)
            RemoveStop(playlist, deleteIndex);
    }

    #endregion

    #region Draw

    public override void Render(in ModuleFrame f)
    {
        st = f.Static ?? StaticAtlas.Empty;
        dy = f.Dyn ?? DynAtlas.Empty;
        if (!f.AtlasVisible || f.Camera == null || f.Window.X <= 0 || f.Window.Y <= 0 || f.Screen.Length < st.Count || dy.Count == 0)
            return;

        HandleInput(f);

        if (!active || !Settings.ShowPlaylists || routes.Count == 0)
            return;

        camera = f.Camera;
        windowSize = f.Window;
        var drawList = ImGui.GetBackgroundDrawList();

        foreach (var (playlist, route) in routes)
        {
            if (!playlist.Show || route.Legs.Count == 0)
                continue;
            var color = Color.FromArgb(255, Color.FromArgb(playlist.Argb));
            if (Settings.ShowPaths)
                DrawLegs(f, drawList, route, color);
            if (Settings.ShowNumbers)
                DrawBadges(f, drawList, route, color);
            if (Settings.ShowArrow)
                DrawArrow(f, drawList, route, color);
        }
    }

    const float OutlineExtraWidth = 2, BadgeRadius = 11, RingGap = 3, RingAmplitude = 4, ArrowHalfSize = 32, ArrowReach = 0.80f, ArrowLabelInset = 0.10f, ArrowOutlineWidth = 2, LabelRounding = 5;
    static readonly Vector2 LabelPadding = new(5, 2);
    static readonly uint LabelBackground = Color.FromArgb(180, 0, 0, 0).ToImgui();
    static readonly uint WhiteColor = Color.White.ToImgui();
    static readonly uint BadgeOutline = Color.FromArgb(230, 0, 0, 0).ToImgui();
    static readonly string[] BadgeNumbers = Enumerable.Range(0, 100).Select(n => n.ToString()).ToArray();

    readonly Vector2[] pathPoints = new Vector2[AtlasRouting.CurvePointCount];
    Camera.CameraSnapshot camera;
    Vector2 windowSize;

    bool OnScreen(Vector2 min, Vector2 max) => max.X >= 0 && max.Y >= 0 && min.X <= windowSize.X && min.Y <= windowSize.Y;

    bool Placed(int id) => id >= 0 && id < dy.Count && id < st.Count && (dy.Flags[id] & (NodeFlag.HasPos | NodeFlag.Dead)) == NodeFlag.HasPos;

    void DrawLegs(in ModuleFrame f, ImDrawListPtr drawList, PlaylistRoute route, Color color)
    {
        var fill = color.ToImgui();
        var outline = Color.FromArgb(color.A, color.R / 4, color.G / 4, color.B / 4).ToImgui();
        var width = Settings.LineWidth;

        foreach (var leg in route.Legs)
        {
            var nodes = leg.Nodes;
            for (var i = 0; i + 1 < nodes.Length && i < leg.Edges.Length; i++)
            {
                var from = nodes[i];
                var to = nodes[i + 1];
                if (!Placed(from) || !Placed(to))
                    continue;

                var count = AtlasRouting.SegmentPoints(st, camera, f.Screen, from, to, leg.Edges[i], pathPoints);
                for (var k = 0; k < count - 1; k++)
                {
                    var a = pathPoints[k];
                    var b = pathPoints[k + 1];
                    var min = Vector2.Min(a, b);
                    var max = Vector2.Max(a, b);
                    if (Vector2.DistanceSquared(a, b) <= 0.0001f || !OnScreen(min, max) || Host.Excluded(min.X, min.Y, max.X, max.Y))
                        continue;
                    drawList.AddLine(a, b, outline, width + OutlineExtraWidth);
                    drawList.AddLine(a, b, fill, width);
                }
            }
        }
    }

    void DrawBadges(in ModuleFrame f, ImDrawListPtr drawList, PlaylistRoute route, Color color)
    {
        var fill = color.ToImgui();
        var time = (float)ImGui.GetTime();
        var number = 0;

        for (var i = 0; i < route.Status.Length; i++)
        {
            if (route.Status[i] != StopStatus.Pending)
                continue;
            number++;
            var id = route.StopIds[i];
            if (!Placed(id) || id >= f.Screen.Length)
                continue;

            var center = f.Screen[id];
            var extent = number == 1 ? BadgeRadius + RingGap + RingAmplitude + 2 : BadgeRadius + 2;
            var min = center - new Vector2(extent);
            var max = center + new Vector2(extent);
            if (!OnScreen(min, max) || Host.ExcludedByUi(min.X, min.Y, max.X, max.Y))
                continue;

            if (number == 1)
            {
                var pulse = (MathF.Sin(time * 4) + 1) / 2;
                var radius = BadgeRadius + RingGap + pulse * RingAmplitude;
                var alpha = (byte)(255 - pulse * 150);
                var ring = Color.FromArgb(alpha, color).ToImgui();
                drawList.AddCircle(center, radius, BadgeOutline, 0, 4);
                drawList.AddCircle(center, radius, ring, 0, 2);
            }

            drawList.AddCircleFilled(center, BadgeRadius + 1.5f, BadgeOutline);
            drawList.AddCircleFilled(center, BadgeRadius, fill);
            var text = number < BadgeNumbers.Length ? BadgeNumbers[number] : number.ToString();
            var size = ImGui.CalcTextSize(text);
            var at = center - size / 2;
            drawList.AddText(new Vector2(MathF.Round(at.X), MathF.Round(at.Y)), WhiteColor, text);
        }
    }

    void DrawArrow(in ModuleFrame f, ImDrawListPtr drawList, PlaylistRoute route, Color color)
    {
        var id = route.StopIds[route.Legs[0].Stop];
        if (!Placed(id) || id >= f.Screen.Length)
            return;

        var node = f.Screen[id];
        var center = windowSize / 2;
        if (Vector2.Distance(node, center) <= Settings.ArrowMinDistance)
            return;

        var position = Vector2.Lerp(center, Vector2.Clamp(node, Vector2.Zero, windowSize), ArrowReach);
        var direction = node - center;
        var rotation = Matrix3x2.CreateRotation(MathF.Atan2(direction.Y, direction.X) + MathF.PI / 2);
        var tip = position + Vector2.Transform(new Vector2(0, -ArrowHalfSize), rotation);
        var right = position + Vector2.Transform(new Vector2(ArrowHalfSize, ArrowHalfSize * 0.75f), rotation);
        var notch = position + Vector2.Transform(new Vector2(0, ArrowHalfSize * 0.25f), rotation);
        var left = position + Vector2.Transform(new Vector2(-ArrowHalfSize, ArrowHalfSize * 0.75f), rotation);
        var minX = MathF.Min(MathF.Min(tip.X, right.X), MathF.Min(notch.X, left.X));
        var minY = MathF.Min(MathF.Min(tip.Y, right.Y), MathF.Min(notch.Y, left.Y));
        var maxX = MathF.Max(MathF.Max(tip.X, right.X), MathF.Max(notch.X, left.X));
        var maxY = MathF.Max(MathF.Max(tip.Y, right.Y), MathF.Max(notch.Y, left.Y));
        if (Host.ExcludedByUi(minX, minY, maxX, maxY))
            return;

        var fill = color.ToImgui();

        drawList.AddQuad(tip, right, notch, left, BadgeOutline, ArrowOutlineWidth + 3);
        drawList.AddQuad(tip, right, notch, left, fill, ArrowOutlineWidth);

        DrawLabel(drawList, route.ArrowLabel, Vector2.Lerp(position, center, ArrowLabelInset), fill);
    }

    void DrawLabel(ImDrawListPtr drawList, string text, Vector2 center, uint color)
    {
        var size = ImGui.CalcTextSize(text) + LabelPadding * 2;
        var min = center - size / 2;
        min = new Vector2(MathF.Round(min.X), MathF.Round(min.Y));
        if (Host.ExcludedByUi(min.X, min.Y, min.X + size.X, min.Y + size.Y))
            return;
        drawList.AddRectFilled(min, min + size, LabelBackground, LabelRounding);
        drawList.AddText(min + LabelPadding, color, text);
    }

    #endregion
}
