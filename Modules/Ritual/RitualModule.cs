using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.PoEMemory.Models;
using ExileCore2.RitualAtlas;
using ExileCore2.Shared.Enums;
using GameOffsets2.Native;
using static ExileMapsLite.ModuleWidgets;
using Color = System.Drawing.Color;

namespace ExileMapsLite;

internal sealed partial class RitualModule : AtlasModule
{
    StaticAtlas st = StaticAtlas.Empty;
    DynAtlas dy = DynAtlas.Empty;
    long neighbourVersion;
    long frameVersion;
    readonly Dictionary<int, int[]> neighbourCache = [];

    RitualSettings Settings => Host.Settings.Ritual;

    public RitualModule(ExileMapsLite host) : base(host)
    {
        compareCoord = CompareCoord;
        LoadRitualMods();
    }

    public override void Tick(in ModuleFrame f)
    {
        Bind(f);
        if (frameVersion == 0)
            ResetDerived();
    }

    void Bind(in ModuleFrame f)
    {
        var version = Host.cache.Version;
        st = f.Static ?? StaticAtlas.Empty;
        dy = f.Dyn ?? DynAtlas.Empty;
        frameVersion = version;
    }

    void ResetDerived()
    {
        neighbourCache.Clear();
        neighbourVersion = 0;
        foretellEntries = null;
        rollMemo.Clear();
        rollSeed = int.MinValue;
        rollLive = -1;
        rollOk = false;
        rollFailed = false;
        riteStatsAt = -RiteCacheMs;
        riteMaxLineAt = -RiteCacheMs;
        riteStateLogged = (int.MinValue, -1, false);
        weightsVersion = 0;
        liveSelectable = [];
        livePlan = [];
        livePlanKey = (int.MinValue, 0, -1, -1, -1, -1, 0, false, false);
        startPlan = [];
        startPlanKey = (int.MinValue, 0, -1, -1, 0, false, false);
        bestStartPlan = [];
        bestStartNote = null;
        bestStartKey = (int.MinValue, -1, 0, false, false);
        routePlan = null;
        routeBlock = null;
        routeStamps.Clear();
        hoverEntries.Clear();
        hoverKey = default;
        hoverId = -1;
    }

    #region Graph

    int[] Neighbours(int id)
    {
        var version = frameVersion;
        if (neighbourVersion != version)
        {
            neighbourCache.Clear();
            neighbourVersion = version;
        }

        if (neighbourCache.TryGetValue(id, out var cached))
            return cached;

        var result = Array.Empty<int>();
        if (id >= 0 && id < st.Count)
        {
            var list = new List<int>();
            for (var k = st.AdjOffset[id]; k < st.AdjOffset[id + 1] && k < st.AdjEdge.Length; k++)
            {
                var edge = st.AdjEdge[k];
                if (edge < 0 || edge >= st.EdgeCount || (st.EdgeA[edge] != id && st.EdgeB[edge] != id))
                    continue;
                var next = st.EdgeA[edge] == id ? st.EdgeB[edge] : st.EdgeA[edge];
                if (next < 0 || next >= st.Count)
                    continue;
                list.Add(next);
            }

            result = list.OrderBy(n => st.Coord[n].X).ThenBy(n => st.Coord[n].Y).ToArray();
        }

        neighbourCache[id] = result;
        return result;
    }

    NodeState StateOf(int id)
    {
        if (id < 0 || id >= dy.Count || (dy.Flags[id] & NodeFlag.Dead) != 0)
            return NodeState.Hidden;
        return (NodeState)dy.State[id];
    }

    string NodeName(int id)
    {
        if (id >= 0 && id < st.Count)
        {
            if (!string.IsNullOrEmpty(st.Name[id]))
                return st.Name[id];
            return st.Coord[id].ToString();
        }

        return "?";
    }

    bool IsDone(int id) => StateOf(id) == NodeState.Visited;

    bool IsFogged(int id) => StateOf(id) == NodeState.Hidden;

    int CompareCoord(int a, int b)
    {
        var p = st.Coord[a];
        var q = st.Coord[b];
        return p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y);
    }

    #endregion

    #region Rite State

    const int RiteBaseLineLength = 5;
    const long RiteCacheMs = 500;

    List<RitualModDef> ritualMods = [];
    Dictionary<string, RitualModDef> ritualModsByKey = new(StringComparer.Ordinal);
    List<string> foretellIds = [];
    Dictionary<GameStat, int> riteStatsCached = [];
    long riteStatsAt = -RiteCacheMs;
    long riteMaxLineAt = -RiteCacheMs;
    int riteMaxLineCached = RiteBaseLineLength;
    (int seed, int depth, bool selecting) riteStateLogged = (int.MinValue, -1, false);

    void LoadRitualMods()
    {
        try
        {
            var path = Path.Combine(Host.DirectoryFullName, "Modules", "Ritual", "ritualmods.json");
            if (!File.Exists(path))
            {
                Host.LogError($"ritualmods.json missing: {path}");
                return;
            }

            var rows = JsonSerializer.Deserialize<List<RitualModDef>>(File.ReadAllText(path), new JsonSerializerOptions { IncludeFields = true, PropertyNameCaseInsensitive = true });
            if (rows == null)
                return;

            var byKey = new Dictionary<string, RitualModDef>(StringComparer.Ordinal);
            foreach (var r in rows)
                if (!string.IsNullOrEmpty(r.id))
                    byKey[r.id] = r;

            ritualMods = rows;
            ritualModsByKey = byKey;
            foretellIds = byKey.Values.OrderBy(d => ForetellText(d), StringComparer.OrdinalIgnoreCase).Select(d => d.id).ToList();
        }
        catch (Exception e)
        {
            Host.LogError($"LoadRitualMods failed: {e.Message}");
        }
    }

    bool ReadRiteState(out int seed, out int depth, out bool selecting)
    {
        seed = 0;
        depth = 0;
        selecting = false;
        try
        {
            var panel = Host.Atlas;
            if (panel == null)
                return false;
            seed = panel.RitualForetoldSeed;
            depth = panel.SelectedForetoldRitualMaps?.Count ?? 0;
            selecting = panel.IsRitualForetoldSelectionActive;

            if (Settings.DebugRolls)
            {
                var state = (seed, depth, selecting);
                if (!state.Equals(riteStateLogged))
                {
                    riteStateLogged = state;
                    Host.LogMessage($"RiteState seed={seed} depth={depth} selecting={selecting} maxLine={RiteMaxLine()} selectable={RiteSelectable().Count}");
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    Comparison<int> compareCoord;

    void FillSelected(List<int> into)
    {
        into.Clear();
        try
        {
            foreach (var c in Host.Atlas?.SelectedForetoldRitualMaps ?? [])
            {
                var id = Host.IdOf(c);
                if (id >= 0 && id < st.Count)
                    into.Add(id);
            }
        }
        catch { into.Clear(); }
    }

    List<int> RiteSelectable()
    {
        var list = new List<int>();
        FillSelectable(list);
        return list;
    }

    void FillSelectable(List<int> into)
    {
        into.Clear();
        try
        {
            foreach (var c in Host.Atlas?.SelectableForetoldRitualMaps ?? [])
            {
                var id = Host.IdOf(c);
                if (id >= 0 && id < st.Count)
                    into.Add(id);
            }

            into.Sort(compareCoord);
        }
        catch { into.Clear(); }
    }

    Dictionary<GameStat, int> RiteStats()
    {
        var now = Environment.TickCount64;
        if (now - riteStatsAt < RiteCacheMs)
            return riteStatsCached;
        riteStatsAt = now;
        try { riteStatsCached = Host.GameController.IngameState.ServerData.AtlasStats ?? []; }
        catch { riteStatsCached = []; }
        return riteStatsCached;
    }

    int RiteMaxLine()
    {
        var now = Environment.TickCount64;
        if (now - riteMaxLineAt < RiteCacheMs)
            return riteMaxLineCached;
        riteMaxLineAt = now;
        riteMaxLineCached = RiteBaseLineLength + RiteStats().GetValueOrDefault(GameStat.MapRitualRiteAdditionalMaps);
        return riteMaxLineCached;
    }

    List<int> Candidates(int tip, List<int> selected)
    {
        var result = new List<int>();
        FillCandidates(tip, selected, result);
        return result;
    }

    void FillCandidates(int tip, List<int> selected, List<int> into)
    {
        into.Clear();
        foreach (var c in Neighbours(tip))
            if (!selected.Contains(c))
                into.Add(c);
        into.Sort(compareCoord);
    }

    #endregion

    #region Foretell Roll

    LineModEntry[] foretellEntries;
    readonly Dictionary<(int depth, int index), List<RitualModDef>> rollMemo = [];
    int rollSeed = int.MinValue;
    int rollLive = -1;
    bool rollOk;
    bool rollFailed;
    int rollFailures;

    static readonly string[] ForetellPrefixes = ["Foretold Proliferation: ", "Foretold Bounty: "];
    static readonly System.Drawing.Color ForetellDefaultColor = System.Drawing.Color.FromArgb(255, 255, 255, 255);
    static readonly System.Drawing.Color ForetellBad = System.Drawing.Color.FromArgb(255, 224, 103, 103);
    static readonly System.Drawing.Color ForetellNeutral = System.Drawing.Color.FromArgb(255, 217, 193, 103);
    static readonly System.Drawing.Color ForetellGood = System.Drawing.Color.FromArgb(255, 111, 207, 122);

    bool BuildForetellRows()
    {
        if (foretellEntries != null)
            return foretellEntries.Length > 0;
        try
        {
            var rows = Host.GameController.Files.RitualAtlasLineMods?.EntriesList;
            if (rows == null || rows.Count == 0)
                return false;

            var stats = RiteStats();
            var built = new List<LineModEntry>(rows.Count);
            foreach (var r in rows)
            {
                var mod = r?.Mod1;
                if (mod == null)
                    continue;
                built.Add(new LineModEntry
                {
                    Weight = (uint)Math.Max(0, r.Weight),
                    Flag14 = (uint)(r.Stat?.ID ?? 0),
                    Keys = (mod.Groups ?? []).Select(g => new LineModKey(g)).ToArray(),
                    Mod = r,
                });
            }

            var usable = built.Count(b => b.Weight > 0 && (b.Flag14 == 0 || stats.GetValueOrDefault((GameStat)b.Flag14) > 0));
            if (Settings.DebugRolls)
                Host.LogMessage($"ForetellRows n={built.Count} usable={usable}");
            if (usable == 0)
                return false;

            foretellEntries = built.ToArray();
            return true;
        }
        catch (Exception e)
        {
            Host.LogError($"BuildForetellRows failed: {e.Message}");
            return false;
        }
    }

    RitualModDef ForetellDef(string key) =>
        ritualModsByKey.TryGetValue(key, out var def) ? def : new RitualModDef { id = key, text = key };

    List<RitualModDef> Roll(int depth, int index)
    {
        var empty = new List<RitualModDef>();
        var panel = Host.Atlas;
        if (panel == null || depth <= 0)
            return empty;

        var seed = panel.RitualForetoldSeed;
        var live = panel.SelectedForetoldRitualMaps?.Count ?? 0;
        if (seed != rollSeed)
        {
            rollOk = false;
            rollFailed = false;
            foretellEntries = null;
        }

        if (seed != rollSeed || live != rollLive)
        {
            rollMemo.Clear();
            rollSeed = seed;
            rollLive = live;
        }

        if (rollMemo.TryGetValue((depth, index), out var cached))
            return cached;

        if (!BuildForetellRows())
        {
            rollFailed = true;
            rollFailures++;
            return empty;
        }

        RollResult roll;
        try { roll = RitualAtlasRoll.Predict((uint)seed, (uint)depth, (uint)index, foretellEntries, RiteStats()); }
        catch (Exception e)
        {
            Host.LogError($"RitualAtlasRoll.Predict failed: {e.Message}");
            rollFailed = true;
            rollFailures++;
            return empty;
        }

        if (!roll.Success || roll.Entries == null || roll.Entries.Count == 0)
        {
            rollFailed = true;
            rollFailures++;
            return empty;
        }

        var result = new List<RitualModDef>(2);
        foreach (var e in roll.Entries)
            if (e.Mod?.Mod1 != null)
                result.Add(ForetellDef(e.Mod.Mod1.Key));

        if (result.Count == 0)
        {
            rollFailed = true;
            rollFailures++;
            return empty;
        }

        if (Settings.DebugRolls)
            Host.LogMessage($"Roll seed={seed} live={live} d={depth} i={index} -> [{string.Join("|", result.Select(p => p.id))}]");

        rollOk = true;
        rollMemo[(depth, index)] = result;
        return result;
    }

    string ForetellText(RitualModDef d)
    {
        if (d == null)
            return "-";
        var t = string.IsNullOrWhiteSpace(d.text) ? d.id : d.text;
        foreach (var pre in ForetellPrefixes)
            if (t.StartsWith(pre, StringComparison.Ordinal))
                return t.Substring(pre.Length);
        return t;
    }

    float Weight(string id) => id != null && Settings.Weights.TryGetValue(id, out var w) ? w : 0f;

    float WeightOf(List<RitualModDef> picks)
    {
        var w = 0f;
        if (picks != null)
            foreach (var p in picks)
                w += Weight(p.id);
        return w;
    }

    System.Drawing.Color ForetellColor(RitualModDef d)
    {
        if (d == null)
            return ForetellDefaultColor;
        var w = Weight(d.id);
        if (MathF.Abs(w) < 0.5f)
            return ForetellDefaultColor;
        var ramp = WeightRampColor(w, 0f, MaxWeight);
        return System.Drawing.Color.FromArgb(ForetellDefaultColor.A, ramp.R, ramp.G, ramp.B);
    }

    static System.Drawing.Color Lerp(System.Drawing.Color a, System.Drawing.Color b, float t) =>
        System.Drawing.Color.FromArgb(
            Math.Clamp((int)(a.A + (b.A - a.A) * t), 0, 255),
            Math.Clamp((int)(a.R + (b.R - a.R) * t), 0, 255),
            Math.Clamp((int)(a.G + (b.G - a.G) * t), 0, 255),
            Math.Clamp((int)(a.B + (b.B - a.B) * t), 0, 255));

    static System.Drawing.Color WeightRampColor(float w, float min, float max)
    {
        var denom = max - min;
        var t = denom > 0.0001f ? Math.Clamp((w - min) / denom, 0f, 1f) : 0.5f;
        return t < 0.5f ? Lerp(ForetellBad, ForetellNeutral, t * 2f) : Lerp(ForetellNeutral, ForetellGood, (t - 0.5f) * 2f);
    }

    #endregion

    #region Prices

    const string DivineBaseName = "Divine Orb";
    const float MaxWeight = 300f;

    readonly Dictionary<string, double> prices = [];
    string priceUnit = "ex";
    string priceNote;
    bool pricesStale = true;

    Func<BaseItemType, double> NinjaBridge()
    {
        try { return Host.GameController.PluginBridge.GetMethod<Func<BaseItemType, double>>("NinjaPrice.GetBaseItemTypeValue"); }
        catch (Exception e)
        {
            Host.LogError($"NinjaPricer bridge lookup failed: {e.Message}");
            return null;
        }
    }

    Dictionary<string, BaseItemType> BaseItemsByName()
    {
        var index = new Dictionary<string, BaseItemType>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var b in Host.GameController.Files.BaseItemTypes.Contents.Values)
                if (!string.IsNullOrEmpty(b?.BaseName))
                    index.TryAdd(b.BaseName, b);
        }
        catch (Exception e) { Host.LogError($"BaseItemsByName failed: {e.Message}"); }
        return index;
    }

    double Price(string id) => id != null && prices.TryGetValue(id, out var v) ? v : 0d;

    float ValueOf(List<RitualModDef> picks)
    {
        var v = 0f;
        if (picks != null)
            foreach (var p in picks)
                v += (float)Price(p.id);
        return v;
    }

    void SetWeight(string id, float w)
    {
        if (string.IsNullOrEmpty(id))
            return;
        Settings.Weights[id] = w;
        weightsVersion++;
    }

    int RefreshPrices(out string note)
    {
        note = null;
        prices.Clear();
        try
        {
            if (ritualMods.Count == 0)
            {
                note = "ritualmods.json not loaded";
                return 0;
            }

            var bridge = NinjaBridge();
            if (bridge == null)
            {
                note = "NinjaPricer not loaded";
                return 0;
            }

            var bases = BaseItemsByName();
            var divRate = bases.TryGetValue(DivineBaseName, out var divBase) ? bridge(divBase) : 0d;
            if (divRate > 0)
                priceUnit = "div";
            else
            {
                divRate = 1d;
                priceUnit = "ex";
            }

            var unpriced = 0;
            foreach (var r in ritualMods)
            {
                if (string.IsNullOrEmpty(r.id) || string.IsNullOrEmpty(r.item))
                    continue;
                if (!bases.TryGetValue(r.item, out var bit))
                {
                    unpriced++;
                    continue;
                }

                var unit = bridge(bit);
                if (unit <= 0)
                {
                    unpriced++;
                    continue;
                }

                prices[r.id] = unit * Math.Max(1, r.count) / divRate;
            }

            note = unpriced > 0 ? $"{prices.Count} priced, {unpriced} unpriced" : $"{prices.Count} priced";
            return prices.Count;
        }
        catch (Exception e)
        {
            note = e.Message;
            Host.LogError($"RefreshPrices failed: {e.Message}");
            return 0;
        }
    }

    int AutoAssignWeights(bool logScale, out string note)
    {
        note = null;
        try
        {
            if (ritualMods.Count == 0)
            {
                note = "ritualmods.json not loaded";
                return 0;
            }

            RefreshPrices(out var refreshNote);
            if (prices.Count == 0)
            {
                note = refreshNote == "NinjaPricer not loaded" ? refreshNote : "no prices available";
                return 0;
            }

            var max = prices.Values.Max();
            if (max <= 0)
            {
                note = "no prices available";
                return 0;
            }

            foreach (var (id, v) in prices)
            {
                var frac = logScale ? Math.Log(1 + v) / Math.Log(1 + max) : v / max;
                Settings.Weights[id] = (float)Math.Round(frac * MaxWeight, 1);
            }

            weightsVersion++;
            note = $"{prices.Count} weighted";
            return prices.Count;
        }
        catch (Exception e)
        {
            note = e.Message;
            Host.LogError($"AutoAssignWeights failed: {e.Message}");
            return 0;
        }
    }

    #endregion

    #region Planner

    int weightsVersion;
    readonly List<int> selectableScratch = [];
    HashSet<int> liveSelectable = [];
    List<int> livePlan = [];
    (int seed, long dver, int depth, int tip, int selectable, int wver, int steps, bool rollOk, bool unlocked) livePlanKey = (int.MinValue, 0, -1, -1, -1, -1, 0, false, false);
    List<int> startPlan = [];
    (int seed, long dver, int start, int wver, int steps, bool rollOk, bool unlocked) startPlanKey = (int.MinValue, 0, -1, -1, 0, false, false);
    List<int> bestStartPlan = [];
    string bestStartNote;
    (int seed, int wver, int steps, bool rollOk, bool unlocked) bestStartKey = (int.MinValue, -1, 0, false, false);

    bool Plannable(int id) => !Settings.UnlockedOnly || !IsFogged(id);

    bool SelectableNow(int id) => liveSelectable.Count == 0 || liveSelectable.Contains(id);

    int StartSteps()
    {
        var steps = Math.Clamp(Settings.PlanSteps, 1, 8);
        var cap = RiteMaxLine();
        return cap > 0 ? Math.Min(steps, cap) : steps;
    }

    float BestPath(int depth, int tip, List<int> selected, int steps, List<int> into, bool liveStep)
    {
        into.Clear();
        if (steps <= 0)
            return 0f;
        var candidates = Candidates(tip, selected);
        if (candidates.Count == 0)
            return 0f;

        var best = float.NegativeInfinity;
        var scratch = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (IsDone(c) || !Plannable(c))
                continue;
            if (liveStep && !SelectableNow(c))
                continue;
            var here = WeightOf(Roll(depth, i));
            selected.Add(c);
            var rest = BestPath(depth + 1, c, selected, steps - 1, scratch, false);
            selected.RemoveAt(selected.Count - 1);
            if (here + rest > best)
            {
                best = here + rest;
                into.Clear();
                into.Add(c);
                into.AddRange(scratch);
            }
        }

        return best == float.NegativeInfinity ? 0f : best;
    }

    float EvaluateStart(int start, int steps, List<int> into)
    {
        into.Clear();
        into.Add(start);
        if (steps <= 1)
            return 0f;
        var tail = new List<int>();
        var score = BestPath(1, start, [start], steps - 1, tail, false);
        into.AddRange(tail);
        return score;
    }

    List<int> LivePlan(int seed, int depth, int tip, List<int> selected)
    {
        var remaining = RiteMaxLine() - depth;
        var steps = remaining > 0 ? Math.Min(Math.Clamp(Settings.PlanSteps, 1, 8), remaining) : 0;
        FillSelectable(selectableScratch);
        var key = (seed, frameVersion, depth, tip, selectableScratch.Count, weightsVersion, steps, rollOk, Settings.UnlockedOnly);
        if (key.Equals(livePlanKey))
            return livePlan;
        liveSelectable = new HashSet<int>(selectableScratch);
        var plan = new List<int>();
        if (steps > 0)
            BestPath(depth, tip, new List<int>(selected), steps, plan, true);
        livePlanKey = key;
        livePlan = plan;
        return plan;
    }

    List<int> PlanFromStart(int seed, int start)
    {
        var steps = StartSteps();
        var key = (seed, frameVersion, start, weightsVersion, steps, rollOk, Settings.UnlockedOnly);
        if (key.Equals(startPlanKey))
            return startPlan;
        var plan = new List<int>();
        EvaluateStart(start, steps, plan);
        startPlanKey = key;
        startPlan = plan;
        return plan;
    }

    void SearchBestStart(int seed, List<int> starts)
    {
        var steps = StartSteps();
        var best = new List<int>();
        var bestScore = float.NegativeInfinity;
        var scratch = new List<int>();
        var looked = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var start in starts)
        {
            if (IsDone(start) || !Plannable(start))
                continue;
            looked++;
            var score = EvaluateStart(start, steps, scratch);
            if (score > bestScore)
            {
                bestScore = score;
                best = new List<int>(scratch);
            }
        }

        sw.Stop();
        bestStartPlan = best;
        bestStartKey = (seed, weightsVersion, steps, rollOk, Settings.UnlockedOnly);
        bestStartNote = $"searched {looked} starts in {sw.ElapsedMilliseconds} ms";
    }

    bool BestStartCurrent(int seed) => bestStartKey.Equals((seed, weightsVersion, StartSteps(), rollOk, Settings.UnlockedOnly));

    void EnsurePrices()
    {
        if (!pricesStale)
            return;
        RefreshPrices(out priceNote);
        pricesStale = false;
    }

    List<StartRow> BuildStartRows(out string note)
    {
        var rows = new List<StartRow>();
        if (frameVersion == 0)
        {
            note = "no ExileMapsLite data";
            return rows;
        }

        try
        {
            EnsurePrices();
            if (!ReadRiteState(out _, out var depth, out var selecting) || !selecting)
            {
                note = "Open Invoke Rite on the atlas.";
                return rows;
            }

            if (depth > 0)
            {
                note = "The Rite has already started.";
                return rows;
            }

            var starts = RiteSelectable();
            var steps = StartSteps();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var scratch = new List<int>();
            foreach (var start in starts)
            {
                if (IsDone(start) || !Plannable(start))
                    continue;
                var weight = EvaluateStart(start, steps, scratch);
                var plan = new List<int>(scratch);

                var value = 0f;
                var walk = new List<int>();
                var at = -1;
                for (var step = 0; step < plan.Count; step++)
                {
                    if (at >= 0)
                    {
                        var cand = Candidates(at, walk);
                        var idx = cand.IndexOf(plan[step]);
                        if (idx >= 0)
                            value += ValueOf(Roll(step, idx));
                    }

                    walk.Add(plan[step]);
                    at = plan[step];
                }

                rows.Add(new StartRow
                {
                    Start = st.Coord[start],
                    Id = start,
                    Name = NodeName(start),
                    Weight = weight,
                    Value = value,
                    Maps = plan.Count,
                    Visible = plan.Count(c => !IsFogged(c)),
                });
            }

            sw.Stop();
            rows.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            note = $"{rows.Count} starts scored in {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception e)
        {
            note = e.Message;
            Host.LogError($"BuildStartRows failed: {e.Message}");
        }

        return rows;
    }

    #endregion

    #region Frame

    const float PanelPad = 6f;
    const float FallbackNodeSize = 40f;
    const float HoverSlack = 0.6f;
    const float RingRadiusFactor = 0.42f;
    const int RingSegments = 32;

    static readonly Color RiteTint = Color.FromArgb(255, 255, 152, 105);
    static readonly Color RiteSub = Color.FromArgb(180, 180, 180, 180);
    static readonly Color RiteTaken = Color.FromArgb(120, 170, 170, 170);
    static readonly uint PanelBg = U32(Color.FromArgb(228, 0, 0, 0));

    sealed class LineBlock
    {
        public readonly List<(string text, Color color)> Lines = [];
        float measuredHeight;
        Vector2 size;

        public Vector2 Measure()
        {
            var lineHeight = ImGui.GetTextLineHeight();
            if (lineHeight != measuredHeight)
            {
                measuredHeight = lineHeight;
                var width = 0f;
                foreach (var (text, _) in Lines)
                    width = MathF.Max(width, ImGui.CalcTextSize(text).X);
                size = new Vector2(width + PanelPad * 2f, Lines.Count * lineHeight + PanelPad * 2f);
            }

            return size;
        }
    }

    sealed record NodeBlock(int Id, LineBlock Block);

    Vector2[] screen = [];
    Camera.CameraSnapshot camera;
    Vector2 windowSize;
    bool searchPending;
    readonly List<int> selectedBuf = [];
    readonly List<int> optionsBuf = [];
    readonly List<int> startsBuf = [];

    public override void Render(in ModuleFrame f)
    {
        Bind(f);
        panelDragging &= panelShown;
        panelShown = false;
        paneled.Clear();

        if (!Settings.ShowForetellings || !f.AtlasVisible || f.Camera == null || f.Screen == null || f.Window.X <= 0 || f.Window.Y <= 0 || frameVersion == 0)
        {
            waypointNote = null;
            return;
        }

        screen = f.Screen;
        camera = f.Camera;
        windowSize = f.Window;

        try { DrawRite(); }
        catch (Exception e) { Host.ModuleError("Ritual", "Render", e); }
    }

    static uint U32(Color c) => ((uint)c.A << 24) | ((uint)c.B << 16) | ((uint)c.G << 8) | c.R;

    string PlanLabel(int id)
    {
        var c = id >= 0 && id < st.Count ? st.Coord[id] : default;
        return $"{NodeName(id)} [{c.X},{c.Y}]";
    }

    bool ScreenPos(int id, out Vector2 pos)
    {
        pos = default;
        if (id < 0 || id >= st.Count || id >= screen.Length)
            return false;
        var flags = st.Flags[id];
        if ((flags & NodeFlag.HasPos) == 0 || (flags & NodeFlag.Dead) != 0)
            return false;
        pos = screen[id];
        return true;
    }

    void FillValidStarts(List<int> into)
    {
        FillSelectable(startsBuf);
        into.Clear();
        foreach (var c in startsBuf)
            if (!IsDone(c))
                into.Add(c);
    }

    float NodeSize(int id, Vector2 center)
    {
        var best = float.MaxValue;
        foreach (var n in Neighbours(id))
        {
            if (!ScreenPos(n, out var p))
                continue;
            var d = Vector2.Distance(center, p);
            if (d > 0.5f && d < best)
                best = d;
        }

        return best == float.MaxValue ? FallbackNodeSize : best;
    }

    void DrawRite()
    {
        if (ritualMods.Count == 0)
            return;
        if (!ReadRiteState(out var seed, out var depth, out var selecting) || !selecting)
            return;

        FillSelected(selectedBuf);
        if (selectedBuf.Count != depth)
            return;
        var atStart = selectedBuf.Count == 0;
        var tip = atStart ? -1 : selectedBuf[^1];
        if (atStart)
            FillValidStarts(optionsBuf);
        else
            FillCandidates(tip, selectedBuf, optionsBuf);
        if (optionsBuf.Count == 0)
            return;

        var hovered = HoveredOption(optionsBuf);
        if (hovered)
            EnsureHover(seed, depth, tip);
        else
        {
            hoverEntries.Clear();
            hoverKey = default;
        }

        if (!Settings.RoutePlanner)
        {
            DrawHoverPanels();
            return;
        }

        EnsurePrices();

        List<int> plan;
        if (atStart)
        {
            if (searchPending)
            {
                var starts = new List<int>();
                FillValidStarts(starts);
                SearchBestStart(seed, starts);
                searchPending = false;
            }

            if (hovered)
                plan = PlanFromStart(seed, hoverId);
            else if (BestStartCurrent(seed))
                plan = bestStartPlan;
            else
                plan = null;

            if (plan == null || plan.Count == 0)
            {
                DrawRoutePanel(HintBlock, true, -1);
                DrawHoverPanels();
                return;
            }
        }
        else
        {
            plan = LivePlan(seed, depth, tip, selectedBuf);
        }

        if (plan == null || plan.Count == 0)
            return;

        EnsureRoute(plan, seed, depth, tip, atStart, hovered);
        foreach (var (id, block) in routeStamps)
            if (ScreenPos(id, out var sp))
                DrawNodePanel(id, sp, NodeSize(id, sp), block, false);

        DrawHoverPanels();
        DrawRoutePanel(routeBlock, atStart, plan[0]);
        DrawHighlight(plan);
    }

    static readonly LineBlock HintBlock = BuildHint();

    static LineBlock BuildHint()
    {
        var block = new LineBlock();
        block.Lines.Add(("Rite not started", RiteTint));
        block.Lines.Add(("hover any glowing map to plan from it, or use Find best start", RiteSub));
        return block;
    }

    #endregion

    #region Hover

    int hoverId = -1;
    readonly List<NodeBlock> hoverEntries = [];
    (int seed, long version, int depth, int selected, int tip, int hovered, int wver, bool rollOk) hoverKey;

    bool HoveredOption(List<int> options)
    {
        var mouse = ImGui.GetMousePos();
        hoverId = -1;
        var bestDist = float.MaxValue;
        foreach (var c in options)
        {
            if (!ScreenPos(c, out var sp))
                continue;
            var size = NodeSize(c, sp);
            var dist = Vector2.Distance(sp, mouse);
            if (dist > size * HoverSlack || dist >= bestDist)
                continue;
            bestDist = dist;
            hoverId = c;
        }

        return hoverId >= 0;
    }

    void EnsureHover(int seed, int depth, int tip)
    {
        if ((seed, frameVersion, depth, selectedBuf.Count, tip, hoverId, weightsVersion, rollOk).Equals(hoverKey))
            return;

        hoverEntries.Clear();
        var failures = rollFailures;
        var next = new List<int>(selectedBuf) { hoverId };
        var onward = Candidates(hoverId, next);
        for (var j = 0; j < onward.Count; j++)
        {
            var c = onward[j];
            if (IsDone(c))
                continue;
            var block = new LineBlock();
            foreach (var p in Roll(depth + 1, j))
                block.Lines.Add((ForetellText(p), ForetellColor(p)));
            if (block.Lines.Count == 0)
                continue;
            hoverEntries.Add(new NodeBlock(c, block));
        }

        hoverKey = failures != rollFailures ? default : (seed, frameVersion, depth, selectedBuf.Count, tip, hoverId, weightsVersion, rollOk);
    }

    void DrawHoverPanels()
    {
        foreach (var (id, block) in hoverEntries)
            if (ScreenPos(id, out var sp))
                DrawNodePanel(id, sp, NodeSize(id, sp), block, true);
    }

    void DrawLines(Vector2 pos, LineBlock block, bool background)
    {
        var size = block.Measure();
        var drawList = ImGui.GetBackgroundDrawList();
        if (background)
            drawList.AddRectFilled(pos, pos + size, PanelBg);
        var lineHeight = ImGui.GetTextLineHeight();
        var y = pos.Y + PanelPad;
        foreach (var (text, color) in block.Lines)
        {
            drawList.AddText(new Vector2(pos.X + PanelPad, y), U32(color), text);
            y += lineHeight;
        }
    }

    void DrawNodePanel(int id, Vector2 center, float nodeSize, LineBlock block, bool byUi)
    {
        if (block.Lines.Count == 0 || !paneled.Add(id))
            return;
        var size = block.Measure();
        var top = (Host.IconTop(st.Coord[id]) ?? center.Y - nodeSize / 2f) - 2f;
        var x = Math.Clamp(center.X - size.X / 2f, 0f, MathF.Max(0f, windowSize.X - size.X));
        var y = top - size.Y;
        if (y < 0f)
            y = center.Y + nodeSize / 2f + 2f;
        var pos = new Vector2(x, y);
        var hit = byUi
            ? Host.ExcludedByUi(pos.X, pos.Y, pos.X + size.X, pos.Y + size.Y)
            : Host.Excluded(pos.X, pos.Y, pos.X + size.X, pos.Y + size.Y);
        if (hit)
            return;
        DrawLines(pos, block, true);
    }

    #endregion

    #region Route Panel

    readonly HashSet<int> paneled = [];
    Vector2 panelSize;
    Vector2 panelGrab;
    bool panelDragging;
    bool panelShown;
    string waypointNote;
    List<int> routePlan;
    LineBlock routeBlock;
    readonly List<NodeBlock> routeStamps = [];
    (List<int> plan, int seed, long version, int depth, int selected, int tip, int wver, bool atStart, bool hovering, bool rollOk, bool rollFailed, string note, string unit, int priced) routeKey;

    void EnsureRoute(List<int> plan, int seed, int depth, int tip, bool atStart, bool hovering)
    {
        var key = (plan, seed, frameVersion, depth, selectedBuf.Count, tip, weightsVersion, atStart, hovering, rollOk, rollFailed, bestStartNote, priceUnit, prices.Count);
        if (routeBlock != null && ReferenceEquals(routePlan, plan) && key.Equals(routeKey))
            return;
        var failures = rollFailures;
        routeBlock = BuildRoute(plan, selectedBuf, depth, atStart, hovering, routeStamps);
        routePlan = plan;
        routeKey = failures != rollFailures ? default : key;
    }

    LineBlock BuildRoute(List<int> plan, List<int> selected, int depth, bool atStart, bool hovering, List<NodeBlock> stamps)
    {
        stamps.Clear();
        var cap = RiteMaxLine();
        var head = atStart
            ? (hovering ? $"Rite plan from {PlanLabel(plan[0])}" : $"Best start: {PlanLabel(plan[0])}   {bestStartNote}")
            : $"Rite plan   {plan.Count} of {Math.Max(0, cap - depth)} left";
        var route = new LineBlock();
        route.Lines.Add(($"{head}   (line {depth}/{cap})", RiteTint));

        var total = 0f;
        var totalWeight = 0f;
        var walk = new List<int>();
        var at = -1;
        for (var k = 0; k < selected.Count; k++)
        {
            var chosen = new List<RitualModDef>();
            if (at >= 0)
            {
                var cand = Candidates(at, walk);
                var idx = cand.IndexOf(selected[k]);
                if (idx >= 0)
                    chosen = Roll(k, idx);
            }

            total += ValueOf(chosen);
            totalWeight += WeightOf(chosen);
            route.Lines.Add(($"{k + 1}. {PlanLabel(selected[k])} (taken)", RiteTaken));
            foreach (var pk in chosen)
                route.Lines.Add(("     " + ForetellText(pk), Color.FromArgb(RiteTaken.A, ForetellColor(pk))));
            walk.Add(selected[k]);
            at = selected[k];
        }

        for (var step = 0; step < plan.Count; step++)
        {
            var picks = new List<RitualModDef>();
            if (at >= 0)
            {
                var cand = Candidates(at, walk);
                var idx = cand.IndexOf(plan[step]);
                if (idx >= 0)
                    picks = Roll(depth + step, idx);
            }

            total += ValueOf(picks);
            var stepWeight = WeightOf(picks);
            totalWeight += stepWeight;

            route.Lines.Add(picks.Count == 0
                ? ($"{depth + step + 1}. {PlanLabel(plan[step])}", RiteSub)
                : ($"{depth + step + 1}. {PlanLabel(plan[step])} ({stepWeight:0.#})", RiteSub));
            foreach (var pk in picks)
                route.Lines.Add(("     " + ForetellText(pk), ForetellColor(pk)));
            if (picks.Count == 0)
                route.Lines.Add(("     -", RiteSub));

            if (step > 0 && picks.Count > 0)
            {
                var stamp = new LineBlock();
                for (var k = 0; k < picks.Count; k++)
                    stamp.Lines.Add((k == 0 ? $"{depth + step + 1}. " + ForetellText(picks[k]) : "    " + ForetellText(picks[k]), ForetellColor(picks[k])));
                stamps.Add(new NodeBlock(plan[step], stamp));
            }

            walk.Add(plan[step]);
            at = plan[step];
        }

        if (!rollOk && rollFailed)
            route.Lines.Add(("ritual mod data not loaded - open the atlas once", RiteSub));
        route.Lines.Add(($"total value {total:0.##} {priceUnit}   weight {totalWeight:0.#}", RiteTint));
        return route;
    }

    void HandlePanelDrag()
    {
        var io = ImGui.GetIO();
        var pos = Settings.PanelPos;
        if (!panelDragging)
        {
            if (!ImGui.IsWindowHovered() || !ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                return;
            if (!Input.GetKeyState(Keys.ShiftKey))
                return;
            panelDragging = true;
            panelGrab = io.MousePos - pos;
        }

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            panelDragging = false;
            return;
        }

        var next = io.MousePos - panelGrab;
        next.X = Math.Clamp(next.X, 0f, MathF.Max(0f, windowSize.X - panelSize.X));
        next.Y = Math.Clamp(next.Y, 0f, MathF.Max(0f, windowSize.Y - panelSize.Y));
        Settings.PanelPos = next;
    }

    void DrawRoutePanel(LineBlock block, bool atStart, int first)
    {
        panelShown = true;
        ImGui.SetNextWindowPos(Settings.PanelPos, ImGuiCond.Always);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                  | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar
                  | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing;
        ImGui.PushStyleColor(ImGuiCol.WindowBg, PanelBg);
        var open = ImGui.Begin("##rite_actions", flags);
        ImGui.PopStyleColor();
        if (open)
        {
            panelSize = ImGui.GetWindowSize();
            HandlePanelDrag();

            foreach (var (text, color) in block.Lines)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, U32(color));
                ImGui.TextUnformatted(text);
                ImGui.PopStyleColor();
            }

            ImGui.BeginDisabled(!atStart);
            if (ImGui.Button("Find best start"))
                searchPending = true;
            ImGui.EndDisabled();

            ImGui.SameLine();
            var waypoints = Host.Waypoints;
            var canWaypoint = first >= 0 && waypoints != null;
            ImGui.BeginDisabled(!canWaypoint);
            if (ImGui.Button("Waypoint to first map") && canWaypoint)
                AddFirstWaypoint(waypoints, first);
            ImGui.EndDisabled();
            if (waypoints == null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Needs the Waypoints module enabled");

            if (!string.IsNullOrEmpty(waypointNote))
                ImGui.TextDisabled(waypointNote);
        }

        ImGui.End();
    }

    void AddFirstWaypoint(WaypointsModule waypoints, int id)
    {
        try
        {
            waypoints.Add(st.Coord[id]);
            waypointNote = $"waypoint on {PlanLabel(id)}";
        }
        catch (Exception e)
        {
            waypointNote = e.Message;
            Host.LogError($"AddWaypoint failed: {e.Message}");
        }
    }

    #endregion

    #region Highlight

    bool WorldPos(int id, out Vector3 pos)
    {
        pos = default;
        if (id < 0 || id >= st.Count || id >= st.Pos.Length)
            return false;
        if ((st.Flags[id] & (NodeFlag.HasPos | NodeFlag.Ghost | NodeFlag.Dead | NodeFlag.PosApprox)) != NodeFlag.HasPos)
            return false;
        pos = st.Pos[id];
        return true;
    }

    float WorldRadius(int id, Vector3 pos)
    {
        var best = float.MaxValue;
        foreach (var n in Neighbours(id))
        {
            if (!WorldPos(n, out var other))
                continue;
            var d = Vector2.Distance(new Vector2(pos.X, pos.Y), new Vector2(other.X, other.Y));
            if (d > 0.01f && d < best)
                best = d;
        }

        return best == float.MaxValue ? 0f : best * RingRadiusFactor;
    }

    void DrawHighlight(List<int> plan)
    {
        if (plan == null || plan.Count == 0)
            return;
        var drawList = ImGui.GetBackgroundDrawList();
        var pulse = 0.5f + 0.5f * MathF.Sin((float)(Environment.TickCount64 / 1000.0 * 3.0));

        for (var step = 0; step < plan.Count; step++)
        {
            var id = plan[step];
            if (!ScreenPos(id, out var sp))
                continue;
            var nodeSize = NodeSize(id, sp);
            var half = nodeSize / 2f;
            if (Host.Excluded(sp.X - half, sp.Y - half, sp.X + half, sp.Y + half))
                continue;

            var isNext = step == 0;
            var color = isNext ? RiteTint : Color.FromArgb(150, RiteTint);
            var thick = isNext ? 4f : 2f;

            if (camera != null && WorldPos(id, out var world))
            {
                var radius = WorldRadius(id, world);
                if (radius > 0f)
                {
                    Ring(drawList, camera, world, radius, color, thick);
                    if (isNext)
                        Ring(drawList, camera, world, radius * (1.15f + pulse * 0.55f), Color.FromArgb((int)(RiteTint.A * (1f - pulse * 0.8f)), RiteTint), 3f);
                    continue;
                }
            }

            drawList.AddCircle(sp, nodeSize * 0.7f, U32(color), RingSegments, thick);
        }
    }

    static void Ring(ImDrawListPtr drawList, Camera.CameraSnapshot camera, Vector3 origin, float radius, Color color, float thickness)
    {
        var col = U32(color);
        Vector2 prev = default;
        for (var i = 0; i <= RingSegments; i++)
        {
            var a = i * MathF.Tau / RingSegments;
            var p = camera.WorldToScreen(new Vector3(origin.X + MathF.Cos(a) * radius, origin.Y + MathF.Sin(a) * radius, origin.Z));
            if (i > 0)
                drawList.AddLine(prev, p, col, thickness);
            prev = p;
        }
    }

    #endregion

    #region Settings Tabs

    const float MinTableHeight = 120f;
    const float WeightBarWidth = 200f;
    const float WeightReadoutWidth = 64f;
    const float WeightStep = 0.1f;
    const string NoDataText = "ExileMapsLite has no data - open the atlas with ExileMapsLite enabled.";

    string weightFilter = "";
    string startFilter = "";
    List<StartRow> startRows = [];
    string startNote;
    int startRowsSeed;
    List<int> weightOrder;
    bool weightDragging;
    bool weightBarActive;
    TableColumn<StartRow>[] startColumns;

    void Bind()
    {
        var version = Host.cache.Version;
        var s = Host.cache.Static;
        var d = Host.cache.Dyn;
        st = s ?? StaticAtlas.Empty;
        dy = d ?? DynAtlas.Empty;
        frameVersion = version;
    }

    public override void DrawSettings()
    {
        Bind();
        TabBar("ritualSettings",
            ("General", DrawGeneralTab),
            ("Weights", DrawWeightsTab),
            ("Starts", DrawStartsTab));
    }

    void DrawGeneralTab()
    {
        var s = Settings;
        ImGui.Checkbox("Show foretelling predictions", ref s.ShowForetellings);

        if (s.ShowForetellings)
        {
            ImGui.Checkbox("Route planner", ref s.RoutePlanner);

            if (s.RoutePlanner)
            {
                ImGui.SliderInt("Maps to plan", ref s.PlanSteps, 1, 8);
                ImGui.Checkbox("Unlocked maps only", ref s.UnlockedOnly);
            }
        }

        if (ImGui.Button("Reset panel position"))
            s.PanelPos = new Vector2(20f, 180f);

        ImGui.Checkbox("Log Rite rolls", ref s.DebugRolls);
    }

    void DrawWeightsTab()
    {
        EnsurePrices();

        if (ImGui.Button("Auto-assign from prices"))
            AutoAssignWeights(Settings.LogScale, out priceNote);
        ImGui.SameLine();
        if (ImGui.Button("Refresh prices"))
            RefreshPrices(out priceNote);
        ImGui.SameLine();
        ImGui.Checkbox("Log scale", ref Settings.LogScale);

        if (!string.IsNullOrEmpty(priceNote))
            ImGui.TextUnformatted(priceNote);

        DrawWeightList();
    }

    void DrawStartsTab()
    {
        if (frameVersion == 0)
        {
            ImGui.TextDisabled(NoDataText);
            return;
        }

        var seed = Host.Atlas?.RitualForetoldSeed ?? 0;
        if (startRows.Count > 0 && seed != startRowsSeed)
        {
            startRows = [];
            startNote = null;
        }

        if (ImGui.Button("Score all starts"))
        {
            startRows = BuildStartRows(out startNote);
            startRowsSeed = seed;
        }

        if (!string.IsNullOrEmpty(startNote))
            ImGui.TextUnformatted(startNote);

        startColumns ??=
        [
            new() { Header = "Map", SortKey = r => r.Name, Draw = (r, _) => CellText($"{r.Name} [{r.Start.X},{r.Start.Y}]") },
            new()
            {
                Header = "Maps",
                Width = 70f,
                SortKey = r => r.Maps,
                Draw = (r, _) =>
                {
                    CellText($"{r.Visible}/{r.Maps}");
                },
            },
            new() { Header = "Weight", DefaultSortDescending = true, Width = 80f, SortKey = r => r.Weight, Draw = (r, _) => CellText(r.Weight.ToString("0.#", CultureInfo.InvariantCulture)) },
            new() { Header = "Value", Width = 110f, SortKey = r => r.Value, Draw = (r, _) => CellText(r.Value.ToString("0.##", CultureInfo.InvariantCulture) + " " + priceUnit) },
        ];

        DrawTable("ritualStarts", startRows, startColumns, ref startFilter, r => r.Name, TableHeight());
    }

    static float TableHeight() => MathF.Max(MinTableHeight, ImGui.GetContentRegionAvail().Y);

    static float SnapWeight(float v) => MathF.Round(v / WeightStep) * WeightStep;

    bool WeightBar(string id, ref float v, float width)
    {
        var h = ImGui.GetFrameHeight();
        if (width < 1f)
            width = 1f;
        const float grab = 6f;

        var p = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##" + id, new Vector2(width, h));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        weightBarActive |= active;
        var travel = MathF.Max(0f, width - grab - 2f);

        var changed = false;
        if (active)
        {
            var t = travel <= 0f ? 0f : Math.Clamp((ImGui.GetIO().MousePos.X - (p.X + 1f + grab * 0.5f)) / travel, 0f, 1f);
            var nv = Math.Clamp(SnapWeight(t * MaxWeight), 0f, MaxWeight);
            if (nv != v)
            {
                v = nv;
                changed = true;
            }
        }

        var dl = ImGui.GetWindowDrawList();
        var max = new Vector2(p.X + width, p.Y + h);
        dl.AddRectFilled(p, max, ImGui.GetColorU32(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg));
        dl.AddRect(p, max, ImGui.GetColorU32(ImGuiCol.Border));
        var gx = p.X + 1f + travel * Math.Clamp(v / MaxWeight, 0f, 1f);
        dl.AddRectFilled(new Vector2(gx, p.Y + 2f), new Vector2(gx + grab, max.Y - 2f), U32(WeightRampColor(v, 0f, MaxWeight)));
        return changed;
    }

    static bool WeightReadout(ref float v)
    {
        var t = v;
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputFloat("##ro", ref t, 0f, 0f, "%.1f");
        if (!ImGui.IsItemDeactivatedAfterEdit())
            return false;
        t = Math.Clamp(SnapWeight(t), 0f, MaxWeight);
        if (t == v)
            return false;
        v = t;
        return true;
    }

    void DrawWeightList()
    {
        ImGui.PushID("ritualWeights");
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##search", "Search...", ref weightFilter, 128);

        var visible = new List<int>();
        for (var i = 0; i < foretellIds.Count; i++)
            if (string.IsNullOrWhiteSpace(weightFilter) || ForetellText(ForetellDef(foretellIds[i])).Contains(weightFilter, StringComparison.OrdinalIgnoreCase))
                visible.Add(i);

        var height = TableHeight();
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.ScrollY;
        var wasDragging = weightDragging;
        weightBarActive = false;
        if (ImGui.BeginTable("t", 3, flags, new Vector2(0, height)))
        {
            ImGui.TableSetupColumn("Foretelling", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Weight", ImGuiTableColumnFlags.WidthFixed, WeightBarWidth);
            ImGui.TableSetupColumn("##ro", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, WeightReadoutWidth);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();

            var specs = ImGui.TableGetSortSpecs();
            if (specs.SpecsCount > 0)
            {
                if (wasDragging && weightOrder != null)
                    ApplyCachedOrder(visible, weightOrder);
                else
                {
                    var byName = specs.Specs.ColumnIndex == 0;
                    var asc = specs.Specs.SortDirection == ImGuiSortDirection.Ascending;
                    visible.Sort((a, b) =>
                    {
                        var compared = byName
                            ? string.Compare(ForetellText(ForetellDef(foretellIds[a])), ForetellText(ForetellDef(foretellIds[b])), StringComparison.OrdinalIgnoreCase)
                            : Weight(foretellIds[a]).CompareTo(Weight(foretellIds[b]));
                        return compared == 0 ? a.CompareTo(b) : asc ? compared : -compared;
                    });
                    weightOrder = new List<int>(visible);
                }
            }
            else
                weightOrder = null;

            var clipper = ImGui.ImGuiListClipper();
            clipper.Begin(visible.Count);
            while (clipper.Step())
                for (var k = clipper.DisplayStart; k < clipper.DisplayEnd; k++)
                    DrawWeightRow(visible[k]);
            clipper.End();
            clipper.Destroy();
            ImGui.EndTable();
        }

        weightDragging = weightBarActive;
        ImGui.PopID();
    }

    void DrawWeightRow(int index)
    {
        var id = foretellIds[index];
        ImGui.PushID(index);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        CellText(ForetellText(ForetellDef(id)));

        ImGui.TableNextColumn();
        var v = Weight(id);
        if (WeightBar("b", ref v, ImGui.GetContentRegionAvail().X))
            SetWeight(id, v);

        ImGui.TableNextColumn();
        if (WeightReadout(ref v))
            SetWeight(id, v);

        ImGui.PopID();
    }

    static void ApplyCachedOrder(List<int> visible, List<int> cached)
    {
        var rest = new HashSet<int>(visible);
        var order = new List<int>(visible.Count);
        foreach (var i in cached)
            if (rest.Remove(i))
                order.Add(i);
        foreach (var i in visible)
            if (rest.Contains(i))
                order.Add(i);
        visible.Clear();
        visible.AddRange(order);
    }

    #endregion
}
