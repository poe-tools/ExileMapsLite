using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;

namespace ExileMapsLite;

[StructLayout(LayoutKind.Explicit)]
struct ConquerorsStateOffsets
{
    [FieldOffset(0x50)] public int Budget;
}

[StructLayout(LayoutKind.Explicit)]
struct ConquerorsMissionBoost
{
    [FieldOffset(0xD9)] public byte Boost;
}

internal sealed class ConquerorsModule : AtlasModule, ISearchSource
{
    public ConquerorsModule(ExileMapsLite host) : base(host)
    {
        wantedFn = c => wanted.Contains(c);
    }

    ConquerorsSettings Settings => Host.Settings.Conquerors;

    public override void DrawSettings() => ModuleWidgets.TabBar("cqSettings", ("General", DrawGeneral), ("Units", DrawUnits));

    #region Settings Tabs

    void DrawGeneral()
    {
        var s = Settings;
        Check("Show units##cq_units", ref s.ShowUnits);
        Check("Replace map name##cq_replace", ref s.ReplaceName);
        Check("Show cost##cq_cost", ref s.ShowCost);
        Check("Show power##cq_power", ref s.ShowPower);
        Check("Compare with my army##cq_compare", ref s.CompareArmy);
        if (ImGui.SliderFloat("Text scale##cq_scale", ref s.TextScale, 0.5f, 2.5f))
            s.Touch();
        Colour("Highlight colour##cq_highlight", ref s.HighlightArgb);
        Colour("Unit colour##cq_unit", ref s.UnitArgb);
        Colour("Power colour##cq_powercol", ref s.PowerArgb);
        Colour("Win colour##cq_win", ref s.WinArgb);
        Colour("Lose colour##cq_lose", ref s.LoseArgb);
        Check("On hidden##cq_onhidden", ref s.OnHidden);
        Check("On locked##cq_onlocked", ref s.OnLocked);
        Check("On unlocked##cq_onunlocked", ref s.OnUnlocked);
        Check("On visited##cq_onvisited", ref s.OnVisited);
    }

    void Check(string label, ref bool value)
    {
        if (ImGui.Checkbox(label, ref value))
            Settings.Touch();
    }

    void Colour(string label, ref int argb)
    {
        var v = ModuleWidgets.ArgbToVec(argb);
        if (ImGui.ColorEdit4(label, ref v, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar))
        {
            argb = ModuleWidgets.VecToArgb(v);
            Settings.Touch();
        }
    }

    readonly List<(string Key, string Label)> unitCatalogue = [];
    readonly List<int> unitView = [];
    string unitFilter = "";
    string unitFilterApplied;

    void EnsureUnitCatalogue()
    {
        if (unitCatalogue.Count > 0)
            return;
        var list = Host.GameController.Files.ConquerorsAtlasRecruits.EntriesList;
        if (list == null || list.Count == 0)
            return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in list)
        {
            var label = r.Name;
            if (label != null && seen.Add(label))
                unitCatalogue.Add((label, label));
        }

        unitCatalogue.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        unitView.Clear();
        unitFilterApplied = null;
    }

    void DrawUnits()
    {
        EnsureUnitCatalogue();
        if (unitCatalogue.Count == 0)
        {
            ImGui.TextDisabled("Open the atlas to load units");
            return;
        }

        ImGui.SetNextItemWidth(260f);
        string filter = unitFilter;
        if (ImGui.InputText("Search##cq_search", ref filter, 64))
            unitFilter = filter ?? "";

        if (unitFilterApplied != unitFilter)
        {
            unitFilterApplied = unitFilter;
            unitView.Clear();
            for (int i = 0; i < unitCatalogue.Count; i++)
                if (unitFilter.Length == 0 || unitCatalogue[i].Label.Contains(unitFilter, StringComparison.OrdinalIgnoreCase))
                    unitView.Add(i);
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit;
        if (!ImGui.BeginTable("##cq_table", 2, flags, new Vector2(0f, 420f)))
            return;
        try
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Unit", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Display", ImGuiTableColumnFlags.WidthFixed, 300f);
            ImGui.TableHeadersRow();

            var s = Settings;
            var clipper = ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(unitView.Count);
                while (clipper.Step())
                    for (int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
                    {
                        int idx = unitView[r];
                        var (key, label) = unitCatalogue[idx];
                        ImGui.PushID(idx);
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(label);
                        ImGui.TableNextColumn();
                        int mode = s.Highlight.Contains(key) ? 2 : s.Hide.Contains(key) ? 0 : 1;
                        int picked = mode;
                        if (ImGui.RadioButton("Hide##cq", mode == 0)) picked = 0;
                        ImGui.SameLine();
                        if (ImGui.RadioButton("Show##cq", mode == 1)) picked = 1;
                        ImGui.SameLine();
                        if (ImGui.RadioButton("Highlight##cq", mode == 2)) picked = 2;
                        if (picked != mode)
                        {
                            s.Hide.Remove(key);
                            s.Highlight.Remove(key);
                            if (picked == 0) s.Hide.Add(key);
                            else if (picked == 2) s.Highlight.Add(key);
                            s.Touch();
                        }

                        ImGui.PopID();
                    }

                clipper.End();
            }
            finally { clipper.Destroy(); }
        }
        finally { ImGui.EndTable(); }
    }

    #endregion

    #region Frame

    internal static int Estimate(int budget, bool boosted) => boosted ? budget * 3 / 2 : budget;

    internal static int Required(int estimate) => estimate * 2 / 3;

    internal byte[] kind = [];
    internal string[] unitKey = [];
    internal string[] unitText = [];
    internal byte[][] unitUtf8 = [];
    internal string[] unitName = [];
    internal int budget;
    internal int ownArmy;
    internal int dataVersion;
    internal string[] powerText = new string[2];
    internal byte[][] powerUtf8 = new byte[2][];

    int[] unitCost = [];
    int classifiedStatic = -1;
    bool wasZero = true;
    bool lastShowCost;
    bool textsBuilt;
    int powerBuiltFor = -1;
    long nextResolveMs;
    int resolveStart;
    long nextArmyMs;
    bool missionLogged;
    Dictionary<string, byte> missionTable;
    readonly HashSet<Vector2i> wanted = [];
    readonly Func<Vector2i, bool> wantedFn;
    readonly List<AtlasNodeRow> rows = [];

    static readonly string[] KnownBoosted = ["Conquerors_Village_Defence_Endgame", "Conquerors_WaterTemple_Endgame", "Conquerors_Ziggurat_Endgame", "Conquerors_Karui_Defence_Endgame"];

    public override void Tick(in ModuleFrame f)
    {
        try
        {
            if (Host.cache.Version == 0)
            {
                ClearAll();
                Host.NameOverride = null;
                namesBuiltFor = -1;
                return;
            }

            var st = f.Static;
            wasZero = false;
            RefreshSets();
            if (st.Version != classifiedStatic || missionTable == null)
                Classify(st);
            if (f.AtlasVisible)
            {
                ResolveOutposts(st);
                RefreshUnitTexts(st);
                ReadBudget(true);
            }

            PublishNames(st);
        }
        catch (Exception ex)
        {
            Host.ModuleError("Conquerors", "Tick", ex);
        }
    }

    public override void Dispose() => Host.NameOverride = null;

    #endregion

    #region Labels

    readonly HashSet<string> hide = [];
    readonly HashSet<string> highlight = [];
    int setsRevision = -1;
    string[] names = [];
    int namesBuiltFor = -1;
    int namesDataVersion = -1;
    int namesRevision = -1;
    bool namesReplace;

    void RefreshSets()
    {
        int rev = Settings.Revision;
        if (rev == setsRevision)
            return;
        setsRevision = rev;
        hide.Clear();
        foreach (var k in Settings.Hide)
            if (k != null)
                hide.Add(k);
        highlight.Clear();
        foreach (var k in Settings.Highlight)
            if (k != null)
                highlight.Add(k);
    }

    void PublishNames(StaticAtlas st)
    {
        bool replace = Settings.ReplaceName;
        if (!replace)
        {
            if (namesReplace || namesBuiltFor != -2)
            {
                Host.NameOverride = null;
                namesReplace = false;
                namesBuiltFor = -2;
            }

            return;
        }

        if (namesReplace && namesDataVersion == dataVersion && namesRevision == Settings.Revision && namesBuiltFor == st.Count)
            return;
        namesReplace = true;
        namesDataVersion = dataVersion;
        namesRevision = Settings.Revision;
        namesBuiltFor = st.Count;
        int n = st.Count;
        if (names.Length < n)
            names = new string[Math.Max(n, names.Length * 2)];
        int m = Math.Min(n, kind.Length);
        for (int i = 0; i < names.Length; i++)
            names[i] = i < m && kind[i] == 1 && unitKey[i] != null && !hide.Contains(unitKey[i]) ? unitText[i] : null;
        Host.NameOverride = names;
    }

    public override void Render(in ModuleFrame f)
    {
        var s = Settings;
        bool units = s.ShowUnits;
        bool power = s.ShowPower && budget > 0;
        if (!units && !power)
            return;
        var st = f.Static;
        var dy = f.Dyn;
        int n = Math.Min(Math.Min(st.Count, kind.Length), f.Screen.Length);
        float size = Host.LabelFontSize(s.TextScale, 0.5f, 2.5f);
        uint unitCol = Color.FromArgb(s.UnitArgb).ToImgui();
        uint highCol = Color.FromArgb(s.HighlightArgb).ToImgui();
        uint powerCol = Color.FromArgb(s.PowerArgb).ToImgui();
        uint winCol = Color.FromArgb(s.WinArgb).ToImgui();
        uint loseCol = Color.FromArgb(s.LoseArgb).ToImgui();
        bool replaceNames = s.ReplaceName && namesReplace;
        bool compare = s.CompareArmy && ownArmy > 0;
        bool nodeShow = Host.Settings.Nodes.Show;
        float radius = nodeShow ? Host.Settings.Nodes.Radius : 0f;
        float offset = Host.Settings.Names.Offset;
        var bounds = f.Bounds;
        for (int i = 0; i < n; i++)
        {
            byte k = kind[i];
            if (k == 0)
                continue;
            byte fl = st.Flags[i];
            if ((fl & NodeFlag.HasPos) == 0 || (fl & (NodeFlag.Dead | NodeFlag.Ghost)) != 0)
                continue;
            var p = f.Screen[i];
            if (!bounds.Contains(p.X, p.Y))
                continue;
            var state = i < dy.Count ? (NodeState)dy.State[i] : NodeState.Hidden;
            bool on = state switch
            {
                NodeState.Visited => s.OnVisited,
                NodeState.Unlocked => s.OnUnlocked,
                NodeState.Locked => s.OnLocked,
                _ => s.OnHidden
            };
            if (!on)
                continue;

            float y = Host.LabelBottom(i);
            if (float.IsNaN(y))
                y = p.Y + radius + offset;

            if (k == 1)
            {
                if (!units)
                    continue;
                var text = unitText[i];
                var key = unitKey[i];
                var utf8 = unitUtf8[i];
                if (text == null || key == null || utf8 == null || hide.Contains(key))
                    continue;
                if (replaceNames && i < names.Length && names[i] != null)
                    continue;
                Host.DrawLabelLine(p.X, y, text, utf8, size, highlight.Contains(key) ? highCol : unitCol);
            }
            else
            {
                if (!power)
                    continue;
                bool boosted = k == 3;
                int idx = boosted ? 1 : 0;
                var text = powerText[idx];
                var utf8 = powerUtf8[idx];
                if (text == null || utf8 == null)
                    continue;
                uint col = compare ? (ownArmy >= Required(Estimate(budget, boosted)) ? winCol : loseCol) : powerCol;
                Host.DrawLabelLine(p.X, y, text, utf8, size, col);
            }
        }
    }

    #endregion

    #region Search

    public int SearchRevision => dataVersion;

    public void AddSearchText(int nodeId, SearchSink sink)
    {
        if ((uint)nodeId >= (uint)kind.Length)
            return;
        var k = kind[nodeId];
        if (k == 1)
        {
            if (nodeId < unitText.Length)
                sink.Add(SearchField.Unit, unitText[nodeId]);
        }
        else if (k == 2 || k == 3)
            sink.Add(SearchField.Power, powerText[k == 3 ? 1 : 0]);
    }

    public bool SearchUnread(int nodeId) => (uint)nodeId < (uint)kind.Length && nodeId < unitKey.Length && kind[nodeId] == 1 && unitKey[nodeId] == null;

    #endregion

    #region Reset

    void ClearAll()
    {
        if (wasZero)
            return;
        wasZero = true;
        classifiedStatic = -1;
        Array.Clear(kind);
        Array.Clear(unitKey);
        Array.Clear(unitText);
        Array.Clear(unitUtf8);
        Array.Clear(unitName);
        Array.Clear(unitCost);
        wanted.Clear();
        rows.Clear();
        budget = 0;
        ownArmy = 0;
        textsBuilt = false;
        powerBuiltFor = -1;
        powerText[0] = powerText[1] = null;
        powerUtf8[0] = powerUtf8[1] = null;
        dataVersion++;
    }

    #endregion

    #region Nodes

    void Classify(StaticAtlas st)
    {
        EnsureMissionTable();
        int n = st.Count;
        if (kind.Length < n)
        {
            int cap = Math.Max(n, kind.Length * 2);
            Array.Resize(ref kind, cap);
            Array.Resize(ref unitKey, cap);
            Array.Resize(ref unitText, cap);
            Array.Resize(ref unitUtf8, cap);
            Array.Resize(ref unitName, cap);
            Array.Resize(ref unitCost, cap);
        }

        bool changed = false;
        wanted.Clear();
        var table = missionTable;
        for (int i = 0; i < n; i++)
        {
            byte k = 0;
            byte fl = st.Flags[i];
            if ((fl & NodeFlag.HasPos) != 0 && (fl & (NodeFlag.Ghost | NodeFlag.Dead)) == 0)
            {
                var area = st.AreaId[i];
                if (area != null)
                {
                    if (area == "Conquerors_Endgame_Recruit")
                        k = 1;
                    else if (table != null && table.TryGetValue(area, out var boost))
                        k = boost != 0 ? (byte)3 : (byte)2;
                }
            }

            if (kind[i] != k)
            {
                kind[i] = k;
                changed = true;
                if (k != 1)
                {
                    unitKey[i] = null;
                    unitText[i] = null;
                    unitUtf8[i] = null;
                    unitName[i] = null;
                    unitCost[i] = 0;
                }
            }

            if (k == 1 && unitKey[i] == null)
                wanted.Add(st.Coord[i]);
        }

        for (int i = n; i < kind.Length; i++)
            if (kind[i] != 0)
            {
                kind[i] = 0;
                changed = true;
            }

        classifiedStatic = st.Version;
        if (changed)
            dataVersion++;
    }

    void EnsureMissionTable()
    {
        if (missionTable != null)
            return;
        var list = Host.GameController.Files.ConquerorsMissions.EntriesList;
        if (list == null || list.Count == 0)
            return;

        var read = new Dictionary<string, byte>(list.Count);
        foreach (var mission in list)
        {
            var id = mission.Area?.Id;
            if (id == null || !id.EndsWith("_Endgame", StringComparison.Ordinal))
                continue;
            byte b = Host.GameController.Memory.Read<ConquerorsMissionBoost>(mission.Address).Boost;
            read[id] = b != 0 ? (byte)1 : (byte)0;
        }

        bool ok = true;
        int set = 0;
        foreach (var kv in read)
            if (kv.Value != 0)
            {
                set++;
                if (Array.IndexOf(KnownBoosted, kv.Key) < 0)
                    ok = false;
            }

        if (set != KnownBoosted.Length)
            ok = false;

        if (!ok)
        {
            if (!missionLogged)
            {
                missionLogged = true;
                Host.LogMessage("ExileMapsLite Conquerors: mission boost flags differ from the four known rows, using the built-in set");
            }

            foreach (var key in read.Keys.ToArray())
                read[key] = Array.IndexOf(KnownBoosted, key) >= 0 ? (byte)1 : (byte)0;
        }

        missionTable = read;
    }

    #endregion

    #region Recruits

    void ResolveOutposts(StaticAtlas st)
    {
        if (wanted.Count == 0 || Host.Atlas == null)
            return;
        long now = Environment.TickCount64;
        if (now < nextResolveMs)
            return;
        nextResolveMs = now + 250;

        try
        {
            var atlas = Host.Atlas;
            if (!AtlasReaders.Current.ReadNodes(atlas, rows, false, wantedFn) && rows.Count == 0)
                return;

            int budgetLeft = 16;
            bool showCost = Settings.ShowCost;
            int total = rows.Count;
            if (resolveStart >= total)
                resolveStart = 0;
            for (int k = 0; k < total && budgetLeft > 0; k++)
            {
                int r = resolveStart;
                resolveStart = r + 1 >= total ? 0 : r + 1;
                var row = rows[r];
                if (row.Element == 0 || !wanted.Contains(row.Coordinate) || !st.Index.TryGetValue(row.Coordinate, out int id) || id >= kind.Length || kind[id] != 1)
                    continue;
                budgetLeft--;
                var recruit = atlas.GetObject<AtlasPanelNode>(row.Element).ConquerorsRecruit;
                if (recruit == null)
                    continue;
                var name = recruit.Name;
                if (name == null)
                    continue;
                unitKey[id] = name;
                unitName[id] = name;
                unitCost[id] = recruit.Cost;
                SetUnitText(id, showCost);
                wanted.Remove(row.Coordinate);
                dataVersion++;
            }
        }
        catch (Exception ex)
        {
            Host.ModuleError("Conquerors", "resolve outposts", ex);
        }
    }

    void RefreshUnitTexts(StaticAtlas st)
    {
        bool showCost = Settings.ShowCost;
        if (textsBuilt && showCost == lastShowCost)
            return;
        lastShowCost = showCost;
        textsBuilt = true;
        int n = Math.Min(st.Count, kind.Length);
        for (int i = 0; i < n; i++)
            if (kind[i] == 1 && unitKey[i] != null)
                SetUnitText(i, showCost);
        dataVersion++;
    }

    void SetUnitText(int id, bool showCost)
    {
        var text = showCost ? string.Create(CultureInfo.InvariantCulture, $"{unitName[id]}  {unitCost[id]}") : unitName[id];
        unitText[id] = text;
        unitUtf8[id] = Encoding.UTF8.GetBytes(text);
    }

    #endregion

    #region Power

    void ReadBudget(bool atlasVisible)
    {
        if (!atlasVisible)
            return;

        int newBudget = 0;
        int newArmy = ownArmy;
        try
        {
            var state = Host.GameController.Game.IngameState.ServerData.Conquerors;
            if (state != null && state.Address != 0)
            {
                newBudget = Math.Max(0, Host.GameController.Memory.Read<ConquerorsStateOffsets>(state.Address).Budget);
                if (Settings.CompareArmy)
                {
                    long now = Environment.TickCount64;
                    if (now >= nextArmyMs)
                    {
                        nextArmyMs = now + 500;
                        newArmy = state.ArmyPower;
                    }
                }
                else
                    newArmy = 0;
            }
            else
                newArmy = 0;
        }
        catch
        {
            newBudget = 0;
            newArmy = 0;
        }

        if (newArmy != ownArmy)
        {
            ownArmy = newArmy;
            dataVersion++;
        }

        if (newBudget != budget)
        {
            budget = newBudget;
            dataVersion++;
        }

        if (budget != powerBuiltFor)
        {
            powerBuiltFor = budget;
            if (budget == 0)
            {
                powerText[0] = powerText[1] = null;
                powerUtf8[0] = powerUtf8[1] = null;
            }
            else
            {
                for (int b = 0; b < 2; b++)
                {
                    var text = string.Create(CultureInfo.InvariantCulture, $"~{Estimate(budget, b == 1):N0}");
                    powerText[b] = text;
                    powerUtf8[b] = Encoding.UTF8.GetBytes(text);
                }
            }
        }
    }

    #endregion
}
