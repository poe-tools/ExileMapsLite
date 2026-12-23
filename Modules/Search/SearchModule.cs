using System.Diagnostics;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;
using RectangleF = System.Drawing.RectangleF;

namespace ExileMapsLite;

internal sealed class SearchModule : AtlasModule
{
    const double BuildBudgetMs = 2;
    const string BarTexture = "AtlasSearchBg.dds";
    static readonly Vector4 WaypointTag = new(0.35f, 0.85f, 1f, 1f);
    static readonly Vector4 TourTag = new(0.5f, 1f, 0.5f, 1f);
    const uint ColorDone = 0xFFA0A0A0, ColorLocked = 0xFF00A5FF, ColorHidden = 0xFF707070, ColorNormal = 0xFFFFFFFF;

    static readonly string[] StepText = BuildStepText();

    static string[] BuildStepText()
    {
        var t = new string[257];
        for (int i = 0; i < 256; i++)
            t[i] = i.ToString();
        t[256] = "-";
        return t;
    }

    readonly Action toggleChanged;
    readonly SearchIndex index = new();
    readonly List<ISearchSource> sources = [];
    string[] rewards = [];
    bool[] rewardRead = [];
    int rewardRevision;
    readonly HashSet<Vector2i> wanted = [];
    readonly Func<Vector2i, bool> wantedFn;
    readonly List<AtlasNodeRow> rows = [];
    long wantedVersion = -1;
    long nextRewardMs;
    internal int RewardsRead;
    internal int RewardsLive;

    internal bool WindowOpen;
    internal readonly SearchResults Results = new();
    internal int HoverId = -1;

    bool pinned;
    string ownText = "";
    string lastHookText = "";
    string query = "";
    bool showUnread;
    SearchTerm[] terms = [];
    string countText = "";
    string unreadText = "";
    string unreadLabel = "Show unread##emlunread";
    string filteredQuery;
    bool filteredHide;
    bool filteredUnread;
    int filteredIndexVersion = -1;
    int filteredStepsVersion = -1;
    long filteredCacheVersion = -1;
    int[] steps;
    long stepsBuiltVersion = -1;
    int stepsVersion;
    Element barEl;
    long nextBarResolveMs;
    long nextBarPollMs;
    bool barFound;
    RectangleF barRect;
    bool focusBox;
    bool queryFromHook;
    bool idle;
    string lastLeague;
    int pendingKind;
    int pendingId = -1;

    SearchSettings Settings => Host.Settings.Search;

    public SearchModule(ExileMapsLite host) : base(host)
    {
        wantedFn = c => wanted.Contains(c);
        Input.RegisterKey(Settings.ToggleHotkey.Value);
        toggleChanged = () => Input.RegisterKey(Settings.ToggleHotkey.Value);
        Settings.ToggleHotkey.OnValueChanged += toggleChanged;
    }

    public override void Dispose()
    {
        Settings.ToggleHotkey.OnValueChanged -= toggleChanged;
    }

    public override void Tick(in ModuleFrame f)
    {
        if (!f.AtlasVisible)
        {
            WindowOpen = false;
            HoverId = -1;
            focusBox = false;
            lastHookText = null;
        }
        long version = Host.cache.Version;
        CheckLeague();
        if (version == 0)
        {
            if (!idle)
            {
                idle = true;
                ResetData();
            }
        }
        else
        {
            idle = false;
            if (f.AtlasVisible && Host.Atlas != null && Synced(f))
            {
                ReadRewards(version, f.Static);
                UpdateSteps(version, f.Static, f.Dyn);
            }
        }
        var live = Host.LiveModules;
        int n = 0;
        bool same = true;
        for (int i = 0; i < live.Count; i++)
            if (live[i] is ISearchSource source)
            {
                if (n >= sources.Count || !ReferenceEquals(sources[n], source))
                    same = false;
                n++;
            }
        if (same && n == sources.Count)
            return;
        sources.Clear();
        for (int i = 0; i < live.Count; i++)
            if (live[i] is ISearchSource source)
                sources.Add(source);
    }

    public override void Render(in ModuleFrame f)
    {
        long version = Host.cache.Version;
        if (f.Static.Count == 0 || version == 0 || !f.AtlasVisible || !Synced(f))
            return;
        CheckLeague();
        try
        {
            index.Build(Host, version, f.Static, f.Dyn, sources, rewards, rewardRead, (long)(BuildBudgetMs * Stopwatch.Frequency / 1000), rewardRevision);
        }
        catch (Exception ex)
        {
            Host.ModuleError("Search", "index", ex);
        }
        if (!ImGui.GetIO().WantTextInput && Settings.ToggleHotkey.PressedOnce())
        {
            WindowOpen = !WindowOpen;
            pinned = WindowOpen;
            focusBox = WindowOpen;
        }
        PollBar();
        if (!WindowOpen)
        {
            HoverId = -1;
            focusBox = false;
            return;
        }
        Refilter(version, f.Dyn);
        DrawWindow(f);
        DrawRings(f);
    }

    public override void DrawSettings()
    {
        var s = Settings;
        bool hook = s.HookIngameSearch;
        if (ImGui.Checkbox("Hook in-game search##search_hook", ref hook))
            s.HookIngameSearch = hook;
        bool highlight = s.HighlightMatches;
        if (ImGui.Checkbox("Highlight matches##search_highlight", ref highlight))
            s.HighlightMatches = highlight;
        bool hide = s.HideCompleted;
        if (ImGui.Checkbox("Hide completed##search_hide", ref hide))
            s.HideCompleted = hide;
        var col = ModuleWidgets.ArgbToVec(s.HighlightArgb);
        if (ImGui.ColorEdit4("Highlight colour##search_colour", ref col, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha))
            s.HighlightArgb = ModuleWidgets.VecToArgb(col);
        ModuleWidgets.Hotkey("Toggle window", "search_toggle", s.ToggleHotkey);
        ImGui.TextUnformatted($"Rewards read: {RewardsRead} / {RewardsLive} maps");
    }

    bool Synced(in ModuleFrame f) => ReferenceEquals(f.Static, Host.cache.Static) && ReferenceEquals(f.Dyn, Host.cache.Dyn);

    void CheckLeague()
    {
        string league = Host.BoundLeague;
        if (league == lastLeague)
            return;
        lastLeague = league;
        ResetData();
    }

    void ResetData()
    {
        index.Clear();
        rewards = [];
        rewardRead = [];
        wanted.Clear();
        wantedVersion = -1;
        nextRewardMs = 0;
        RewardsRead = 0;
        RewardsLive = 0;
        steps = null;
        stepsBuiltVersion = -1;
        stepsVersion++;
    }

    #region Rewards

    void ReadRewards(long version, StaticAtlas st)
    {
        try
        {
            if (st.Count == 0)
                return;
            if (rewardRead.Length < st.Count)
            {
                int cap = Math.Max(st.Count, rewardRead.Length * 2);
                Array.Resize(ref rewardRead, cap);
                Array.Resize(ref rewards, cap);
            }
            if (version != wantedVersion)
            {
                wantedVersion = version;
                RebuildWanted(st);
            }
            if (wanted.Count == 0)
                return;
            long now = Environment.TickCount64;
            if (now < nextRewardMs)
                return;
            nextRewardMs = now + 2000;

            var atlas = Host.Atlas;
            if (!AtlasReaders.Current.ReadNodes(atlas, rows, false, wantedFn) && rows.Count == 0)
                return;
            bool changed = false;
            int got = 0;
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                if (row.Element == 0 || !wanted.Contains(row.Coordinate) || !st.Index.TryGetValue(row.Coordinate, out int id) || id >= st.Count)
                    continue;
                var reward = atlas.GetObject<AtlasPanelNode>(row.Element).HideoutReward;
                string text = null;
                if (reward != null)
                {
                    var raw = reward.Reward;
                    text = !string.IsNullOrWhiteSpace(raw) ? raw : index.Pretty(reward.Id);
                }
                if (string.IsNullOrWhiteSpace(text))
                    text = null;
                if (!rewardRead[id] || rewards[id] != text)
                    changed = true;
                rewardRead[id] = true;
                rewards[id] = text;
                if (text != null)
                    got++;
            }
            RewardsRead = got;
            if (changed)
                rewardRevision++;
        }
        catch (Exception ex)
        {
            Host.ModuleError("Search", "rewards", ex);
        }
    }

    void RebuildWanted(StaticAtlas st)
    {
        wanted.Clear();
        int live = 0;
        bool changed = false;
        int n = st.Count;
        for (int i = 0; i < n; i++)
        {
            byte sf = st.Flags[i];
            if ((sf & NodeFlag.HasPos) == 0 || (sf & (NodeFlag.Ghost | NodeFlag.Dead)) != 0)
                continue;
            string name = st.Name[i];
            if (name != null && name.Contains("Hideout", StringComparison.OrdinalIgnoreCase))
            {
                live++;
                wanted.Add(st.Coord[i]);
            }
            else if (!rewardRead[i])
            {
                rewardRead[i] = true;
                changed = true;
            }
        }
        RewardsLive = live;
        if (changed)
            rewardRevision++;
        nextRewardMs = 0;
    }

    #endregion

    #region Steps

    void UpdateSteps(long version, StaticAtlas st, DynAtlas dy)
    {
        if (version == stepsBuiltVersion)
            return;
        stepsBuiltVersion = version;
        try
        {
            AtlasRouting.BuildSteps(st, dy, Host.locks, out var built, out _, out _);
            steps = built;
            stepsVersion++;
        }
        catch (Exception ex)
        {
            Host.ModuleError("Search", "steps", ex);
        }
    }

    #endregion

    #region Bar

    void PollBar()
    {
        if (!Settings.HookIngameSearch)
        {
            barFound = false;
            lastHookText = "";
            return;
        }
        long now = Environment.TickCount64;
        if (now < nextBarPollMs)
            return;
        nextBarPollMs = now + 100;

        string text;
        try
        {
            text = ReadGameBar(now, out var rect);
            barFound = text != null;
            if (barFound)
                barRect = rect;
        }
        catch (Exception ex)
        {
            Host.ModuleError("Search", "bar", ex);
            barEl = null;
            barFound = false;
            text = null;
        }

        if (text == null || text == lastHookText)
            return;
        lastHookText = text;
        if (text.Length > 0)
        {
            query = text;
            ownText = text;
            queryFromHook = true;
            if (!WindowOpen)
            {
                WindowOpen = true;
                pinned = false;
                focusBox = false;
            }
        }
        else if (WindowOpen && !pinned)
            WindowOpen = false;
        else if (WindowOpen && queryFromHook)
        {
            query = "";
            ownText = "";
            queryFromHook = false;
        }
    }

    string ReadGameBar(long now, out RectangleF rect)
    {
        rect = default;
        if (barEl == null || !barEl.IsValid)
        {
            barEl = null;
            if (now < nextBarResolveMs)
                return null;
            nextBarResolveMs = now + 1000;
            var worldMap = Host.GameController.IngameState.IngameUi.WorldMap;
            var children = worldMap?.Children;
            if (children == null)
                return null;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child != null && string.Equals(Host.TextureFile(child), BarTexture, StringComparison.OrdinalIgnoreCase))
                {
                    barEl = child;
                    break;
                }
            }
            if (barEl == null)
                return null;
        }

        var top = barEl.Children;
        if (top == null || top.Count == 0)
            return null;
        var inner = top[0]?.Children;
        if (inner == null || inner.Count < 2 || inner[1] == null)
            return null;
        string text = inner[1].Text;
        var r = barEl.GetClientRect();
        rect = new RectangleF(r.X, r.Y, r.Width, r.Height);
        return text?.Trim() ?? "";
    }

    #endregion

    #region Window

    void Refilter(long cacheVersion, DynAtlas dy)
    {
        bool hide = Settings.HideCompleted;
        if (filteredQuery == query && filteredHide == hide && filteredUnread == showUnread && filteredIndexVersion == index.Version
            && filteredStepsVersion == stepsVersion && filteredCacheVersion == cacheVersion)
            return;
        filteredQuery = query;
        filteredHide = hide;
        filteredUnread = showUnread;
        filteredIndexVersion = index.Version;
        filteredStepsVersion = stepsVersion;
        filteredCacheVersion = cacheVersion;
        try
        {
            terms = SearchIndex.Parse(query);
            index.Filter(terms, hide, showUnread, dy, steps, Results);
        }
        catch (Exception ex)
        {
            Results.Count = 0;
            Results.UnreadPool = 0;
            Host.ModuleError("Search", "filter", ex);
        }
        countText = $"{Results.Count} maps";
        unreadLabel = $"Show {Results.UnreadPool} unread##emlunread";
        unreadText = $"{Results.UnreadPool} maps not fully read";
    }

    void DrawWindow(in ModuleFrame f)
    {
        var anchor = barFound ? new Vector2(barRect.Left, barRect.Bottom + 4f) : new Vector2(20f, 120f);
        bool bounded = f.Window.X > 0f && f.Window.Y > 0f;
        var max = bounded ? f.Window : new Vector2(10000f, 10000f);

        ImGui.SetNextWindowPos(anchor, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(560f, 420f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(MathF.Min(320f, max.X), MathF.Min(160f, max.Y)), max);
        var flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing;
        HoverId = -1;
        pendingKind = 0;
        bool open = true;
        try
        {
            if (ImGui.Begin("Map search##emlsearch", ref open, flags))
            {
                DrawBar();
                DrawTable(f);
                DrawFooter();
            }
        }
        finally { ImGui.End(); }
        if (!open)
        {
            WindowOpen = false;
            pinned = false;
        }
        RunPending(f.Static);
    }

    void RunPending(StaticAtlas st)
    {
        int kind = pendingKind;
        int id = pendingId;
        pendingKind = 0;
        pendingId = -1;
        if (kind == 0)
            return;
        try
        {
            if (kind == 1)
                ToggleWaypoint(st, id);
            else
                TogglePlaylist(st, id);
        }
        catch (Exception ex)
        {
            Host.ModuleError("Search", "action", ex);
        }
    }

    void DrawBar()
    {
        ImGui.SetNextItemWidth(200f);
        if (focusBox)
        {
            ImGui.SetKeyboardFocusHere();
            focusBox = false;
        }
        string text = ownText;
        if (ImGui.InputTextWithHint("##emlq", "Search maps...", ref text, 128) && text != ownText)
        {
            ownText = text ?? "";
            query = ownText;
            pinned = true;
            queryFromHook = false;
        }
        ImGui.SameLine();
        ImGui.TextUnformatted(countText);
        ImGui.SameLine();
        ImGui.Checkbox(unreadLabel, ref showUnread);
        var playlists = Host.Playlists;
        if (playlists != null && playlists.IsActive)
            DrawPlaylistCombo(playlists);
    }

    void DrawPlaylistCombo(PlaylistsModule playlists)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Playlist");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f);
        var active = playlists.ActivePlaylist;
        if (ImGui.BeginCombo("##emlplaylist", active?.Name ?? "(none)"))
        {
            try
            {
                var lists = playlists.Lists;
                for (int i = 0; i < lists.Count; i++)
                {
                    var p = lists[i];
                    ImGui.PushID(i);
                    try
                    {
                        if (ImGui.Selectable(p.Name ?? "", ReferenceEquals(p, active)))
                            playlists.SetActive(p);
                    }
                    finally { ImGui.PopID(); }
                }
            }
            finally { ImGui.EndCombo(); }
        }
        DrawPlaylistEdit(playlists);
    }

    void DrawPlaylistEdit(PlaylistsModule playlists)
    {
        var active = playlists.ActivePlaylist;
        if (active != null)
        {
            ImGui.SameLine();
            string name = active.Name ?? "";
            ImGui.SetNextItemWidth(140f);
            if (ImGui.InputText("##emlplname", ref name, 32) && name != active.Name)
                playlists.Rename(active, name);
        }
        ImGui.SameLine();
        if (ImGui.Button("New##emlplnew"))
            playlists.NewPlaylist();
    }

    void DrawTable(in ModuleFrame f)
    {
        var st = f.Static;
        var dy = f.Dyn;
        const ImGuiTableFlags tableFlags = ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable;
        if (!ImGui.BeginTable("##emlres", 4, tableFlags, new Vector2(0f, -ImGui.GetFrameHeightWithSpacing())))
            return;
        try
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 200f);
            ImGui.TableSetupColumn("Steps", ImGuiTableColumnFlags.WidthFixed, 50f);
            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthFixed, 220f);
            ImGui.TableSetupColumn("Modifiers", ImGuiTableColumnFlags.WidthFixed, 480f);
            ImGui.TableHeadersRow();

            var results = Results;
            var clipper = ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(results.Count);
                while (clipper.Step())
                    for (int r = clipper.DisplayStart; r < clipper.DisplayEnd && r < results.Count; r++)
                        DrawRow(st, dy, r);
                clipper.End();
            }
            finally { clipper.Destroy(); }
        }
        finally { ImGui.EndTable(); }
    }

    void DrawRow(StaticAtlas st, DynAtlas dy, int r)
    {
        var results = Results;
        int id = results.Ids[r];
        if (id < 0 || id >= st.Count)
            return;
        uint color = ColorNormal;
        if (Host.locks.IsLocked(id))
            color = ColorLocked;
        else if (id < dy.Count)
        {
            byte state = dy.State[id];
            if (state == (byte)NodeState.Visited)
                color = ColorDone;
            else if (state == (byte)NodeState.Hidden)
                color = ColorHidden;
        }

        ImGui.PushID(id);
        try
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            bool clicked;
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            try { clicked = ImGui.Selectable(st.Name[id] ?? "", false, ImGuiSelectableFlags.SpanAllColumns); }
            finally { ImGui.PopStyleColor(); }
            if (ImGui.IsItemHovered())
                HoverId = id;
            if (clicked)
            {
                bool ctrl = ImGui.GetIO().KeyCtrl;
                if (ctrl && Host.Playlists != null)
                {
                    pendingKind = 2;
                    pendingId = id;
                }
                else if (!ctrl && Host.Waypoints != null)
                {
                    pendingKind = 1;
                    pendingId = id;
                }
            }
            if (index.HasField(id, SearchField.Waypoint))
            {
                ImGui.SameLine();
                ImGui.TextColored(WaypointTag, "[Waypoint]");
            }
            if (index.HasField(id, SearchField.List))
            {
                ImGui.SameLine();
                ImGui.TextColored(TourTag, "[Tour]");
            }
            if (results.Pool[r])
            {
                ImGui.SameLine();
                ImGui.TextDisabled("[unread]");
            }
            ImGui.TableNextColumn();
            int step = steps != null && id < steps.Length ? steps[id] : -1;
            ImGui.TextUnformatted(step < 0 ? StepText[256] : StepText[Math.Min(step, 255)]);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(id < index.ContentCol.Length ? index.ContentCol[id] ?? "" : "");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(id < index.ModCol.Length ? index.ModCol[id] ?? "" : "");
        }
        finally { ImGui.PopID(); }
    }

    void DrawFooter()
    {
        if (!index.IsComplete)
            ImGui.TextDisabled("indexing...");
        else if (Results.UnreadPool > 0)
            ImGui.TextDisabled(unreadText);
    }

    #endregion

    #region Actions

    void ToggleWaypoint(StaticAtlas st, int id)
    {
        var waypoints = Host.Waypoints;
        if (waypoints == null || id < 0 || id >= st.Count)
            return;
        var coord = st.Coord[id];
        if (waypoints.Has(coord))
            waypoints.Remove(coord);
        else
            waypoints.Add(coord);
    }

    void TogglePlaylist(StaticAtlas st, int id)
    {
        var playlists = Host.Playlists;
        if (playlists == null || id < 0 || id >= st.Count)
            return;
        var playlist = playlists.ActivePlaylist;
        var coord = st.Coord[id];
        if (playlist != null)
            for (int i = 0; i < playlist.Stops.Count; i++)
                if (playlist.Stops[i].X == coord.X && playlist.Stops[i].Y == coord.Y)
                {
                    playlists.RemoveStop(playlist, i);
                    return;
                }
        playlist ??= playlists.NewPlaylist();
        playlists.AddStop(playlist, id);
    }

    #endregion

    #region Rings

    const int MaxRings = 500;
    const float RingRadius = 16f, RingAmplitude = 3f, RingWidth = 2f;
    const int RingSegments = 24;

    void DrawRings(in ModuleFrame f)
    {
        var st = f.Static;
        int limit = Math.Min(f.Screen.Length, st.Count);
        bool all = Settings.HighlightMatches;
        if (!all && HoverId < 0)
            return;
        var dl = ImGui.GetBackgroundDrawList();
        uint baseColor = Color.FromArgb(255, Color.FromArgb(Settings.HighlightArgb)).ToImgui();
        float pulse = (MathF.Sin((float)(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency) * 4f) + 1f) * 0.5f;
        float radius = RingRadius + pulse * RingAmplitude;
        uint ring = (baseColor & 0x00FFFFFFu) | ((uint)(255 - pulse * 120f) << 24);
        if (all)
        {
            int drawn = 0;
            for (int i = 0; i < Results.Count && drawn < MaxRings; i++)
            {
                int id = Results.Ids[i];
                if (id == HoverId)
                    continue;
                if (DrawRing(f, dl, st, limit, id, radius, ring, RingWidth))
                    drawn++;
            }
        }
        if (HoverId >= 0)
            DrawRing(f, dl, st, limit, HoverId, radius, baseColor, RingWidth * 2f);
    }

    bool DrawRing(in ModuleFrame f, ImDrawListPtr dl, StaticAtlas st, int limit, int id, float radius, uint color, float width)
    {
        if ((uint)id >= (uint)limit)
            return false;
        byte sf = st.Flags[id];
        if ((sf & NodeFlag.HasPos) == 0 || (sf & (NodeFlag.Ghost | NodeFlag.Dead)) != 0)
            return false;
        var p = f.Screen[id];
        if (!f.Bounds.Contains(p.X, p.Y))
            return false;
        float e = radius + width;
        if (Host.ExcludedByUi(p.X - e, p.Y - e, p.X + e, p.Y + e))
            return false;
        dl.AddCircle(p, radius, color, RingSegments, width);
        return true;
    }

    #endregion
}
