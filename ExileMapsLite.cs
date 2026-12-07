using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using ExileCore2;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite : BaseSettingsPlugin<ExileMapsLiteSettings>
{
    #region Lifecycle

    const int CountCheckMs = 250;

    volatile bool refreshing;
    volatile bool resetCaches;
    const long MinWriteGapMs = 250;
    long lastWriteMs;
    long lastRefreshMs;
    long lastCountCheckMs;
    int lastDescriptionCount = -1;

    public override bool Initialise()
    {
        Name = "ExileMapsLite";
        Settings.Cache.ForgetSaved.OnPressed = OnForgetPressed;
        RegisterBridge();
        return true;
    }

    public override void AreaChange(AreaInstance area)
    {
        resetCaches = true;
        leagueCheck = true;
        TrySave(false);
    }

    AtlasPanel Atlas => GameController?.Game?.IngameState?.IngameUi?.WorldMap?.AtlasPanel;

    public override void Tick()
    {
        var atlas = Atlas;
        bool visible = atlas is { IsVisible: true };
        if (atlasWasVisible && !visible)
            TrySave(false);
        if (visible && !atlasWasVisible)
        {
            leagueCheck = true;
            fullDyn = true;
        }
        atlasWasVisible = visible;
        if (!refreshing)
            TickLoad();
        if (!visible)
        {
            lastRefreshMs = 0;
            return;
        }

        if (refreshing || loading)
            return;

        if (leagueCheck)
        {
            if (!CheckLeague())
                return;
            leagueCheck = false;
        }

        if (resetCaches)
        {
            lastDescriptionCount = -1;
            lastRefreshMs = 0;
            resetCaches = false;
        }

        TickLoad();
        if (refreshing || loading)
            return;

        long now = Environment.TickCount64;
        bool due = now - lastRefreshMs >= Settings.RefreshMs.Value;
        if (!due && now - lastCountCheckMs >= CountCheckMs)
        {
            lastCountCheckMs = now;
            due = atlas.Descriptions.Count != lastDescriptionCount;
        }
        if (!due || now - lastWriteMs < MinWriteGapMs)
            return;

        refreshing = true;
        lastRefreshMs = now;
        lastWriteMs = now;
        Task.Run(() =>
        {
            try
            {
                lastDescriptionCount = atlas.Descriptions.Count;
                long t = Stopwatch.GetTimestamp();
                RefreshStatic(atlas);
                AtlasPerf.Record("static", Stopwatch.GetTimestamp() - t);
                if (leagueCheck)
                    return;
                t = Stopwatch.GetTimestamp();
                RefreshDynamic(atlas);
                AtlasPerf.Record("dyn", Stopwatch.GetTimestamp() - t);
                t = Stopwatch.GetTimestamp();
                RefreshExtras(atlas);
                AtlasPerf.Record("extras", Stopwatch.GetTimestamp() - t);
            }
            catch (Exception e) { LogError($"ExileMapsLite refresh: {e.Message}"); }
            finally { refreshing = false; }
        });
    }

    #endregion

    #region Snapshot

    const float MeasureMarginFraction = 0.5f;
    const float MeasureMarginPx = 200f;
    const int MaxBadges = 16;
    volatile RenderExtras extras = RenderExtras.Empty;
    AtlasPanelNode[] extraEls = [];
    readonly Vector4[][] boxRing = [[], []];
    int boxNext;
    readonly List<NodeBox> buttonScratch = [];
    readonly HashSet<int> buttonNodes = [];

    void RefreshExtras(AtlasPanel atlas)
    {
        var st = cache.Static;
        int count = st.Count;
        if (count == 0)
        {
            extras = RenderExtras.Empty;
            return;
        }
        if (extraEls.Length < count)
            extraEls = new AtlasPanelNode[Math.Max(count, extraEls.Length * 2)];

        var boxes = boxRing[boxNext];
        if (boxes.Length < count)
            boxes = boxRing[boxNext] = new Vector4[Math.Max(count, boxes.Length * 2)];
        var previous = extras.IconBox;
        int kept = Math.Min(previous.Length, count);
        Array.Copy(previous, boxes, kept);
        Array.Clear(boxes, kept, boxes.Length - kept);
        bool shown = atlas.IsVisible;
        var size = lastWindowSize;
        var cam = atlas.Camera?.Snapshot;
        bool sized = cam != null && size.X > 0 && size.Y > 0;
        float x0 = -(size.X * MeasureMarginFraction + MeasureMarginPx), x1 = size.X - x0;
        float y0 = -(size.Y * MeasureMarginFraction + MeasureMarginPx), y1 = size.Y - y0;
        try
        {
            buttonNodes.Clear();
            foreach (var b in atlas.Buttons)
                if (b is { IsVisible: true } && st.Index.TryGetValue(b.Coordinate, out int bi))
                    buttonNodes.Add(bi);
            foreach (var d in atlas.Descriptions)
            {
                if (!st.Index.TryGetValue(d.Coordinate, out int id))
                    continue;
                bool drawable = Drawable(st.Flags[id]);
                bool inWindow = true;
                if (drawable && sized)
                {
                    var p = cam.WorldToScreen(st.Pos[id]);
                    inWindow = p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1;
                }
                bool measure = drawable && inWindow;
                if (!measure && !buttonNodes.Contains(id))
                    continue;
                var el = d.Element;
                if (el == null)
                {
                    if (measure)
                        boxes[id] = default;
                    continue;
                }
                extraEls[id] = el;
                if (measure)
                    boxes[id] = shown && el.IsVisibleLocal ? IconBoxOf(el) : default;
            }
            for (int i = 0; i < count; i++)
                if (!Drawable(st.Flags[i]))
                    boxes[i] = default;
            extras = new RenderExtras(boxes, ButtonBoxes(atlas, st, extraEls));
            boxNext ^= 1;
        }
        finally
        {
            Array.Clear(extraEls);
        }
    }

    static Vector4 RelativeToCentre(ExileCore2.Shared.RectangleF node, ExileCore2.Shared.RectangleF r) =>
        new(r.X - (node.X + node.Width / 2), r.Y - (node.Y + node.Height / 2), r.Width, r.Height);

    static NodeState StateOf(AtlasPanelNode el, bool shown) =>
        el.IsVisited || el.IsCompleted ? NodeState.Visited
        : el.IsUnlocked ? NodeState.Unlocked
        : shown && el.IsVisibleLocal ? NodeState.Locked
        : NodeState.Hidden;

    NodeBox[] ButtonBoxes(AtlasPanel atlas, StaticAtlas st, AtlasPanelNode[] elements)
    {
        var list = buttonScratch;
        list.Clear();
        foreach (var b in atlas.Buttons)
        {
            if (b is not { IsVisible: true } || !st.Index.TryGetValue(b.Coordinate, out int ni))
                continue;
            var el = elements[ni];
            if (el == null)
                continue;
            var nr = el.GetClientRect();
            var br = b.GetClientRect();
            if (nr.Width <= 0 || br.Width <= 0 || br.Height <= 0)
                continue;
            list.Add(new NodeBox(ni, RelativeToCentre(nr, br)));
        }
        return [.. list];
    }

    static Vector4 IconBoxOf(AtlasPanelNode el)
    {
        if (el.ChildCount == 0)
            return default;
        var icons = el.Children[0];
        if (icons is not { IsVisibleLocal: true })
            return default;
        var nr = el.GetClientRect();
        var ir = icons.GetClientRect();
        if (nr.Width <= 0 || ir.Width <= 0 || ir.Height <= 0)
            return default;
        float x0 = ir.X, y0 = ir.Y, x1 = ir.X + ir.Width, y1 = ir.Y + ir.Height;
        var badges = icons.Children;
        int badgeCount = Math.Min(badges.Count, MaxBadges);
        for (int i = 0; i < badgeCount; i++)
        {
            var badge = badges[i];
            if (badge is not { IsVisibleLocal: true })
                continue;
            var br = badge.GetClientRect();
            if (br.Width <= 0 || br.Height <= 0)
                continue;
            x0 = Math.Min(x0, br.X);
            y0 = Math.Min(y0, br.Y);
            x1 = Math.Max(x1, br.X + br.Width);
            y1 = Math.Max(y1, br.Y + br.Height);
        }
        return RelativeToCentre(nr, new ExileCore2.Shared.RectangleF(x0, y0, x1 - x0, y1 - y0));
    }

    static (Vector2i, Vector2i) EdgeKey(Vector2i a, Vector2i b) =>
        a.X < b.X || (a.X == b.X && a.Y <= b.Y) ? (a, b) : (b, a);

    #endregion

    #region Curves

    const int CurveSteps = 24;

    bool curveLayoutWarned;

    static Vector3 Round(Vector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));

    const long CurveRecheckMs = 2000;
    const int RecordStride = 184;
    const int RecordChunk = 128;
    readonly List<ConnectionCurve> recordScratch = [];
    long pendingCurveCount;
    long pendingCurveRecords;
    ulong pendingCurveHash;
    byte[] recordBuf = [];

    bool TryConnectionHeader(long page, out long embed, out WorldMapConnections header)
    {
        var mem = GameController.Memory;
        embed = mem.Read<WorldMapEndgamePage>(page).ConnectionsOwner + WorldMapConnections.OffsetInOwner;
        header = mem.Read<WorldMapConnections>(embed);
        return header.Records != 0 && header.Count > 0 && header.Count <= header.Capacity && header.Count <= 100_000;
    }

    bool CurveSyncDue(long page)
    {
        bool timer = Environment.TickCount64 - lastCurveSyncMs >= CurveRecheckMs;
        if (!TryConnectionHeader(page, out _, out var header))
            return timer;
        if (header.Count != lastCurveCount || header.Records != lastCurveRecords)
            return true;
        if (!timer)
            return false;
        if (ReadRawRecords(page, out _, out _, out int length) != RawStatus.Ok || HashRecords(length) != lastCurveHash)
            return true;
        lastCurveSyncMs = Environment.TickCount64;
        return false;
    }

    ulong HashRecords(int length)
    {
        ulong h = 14695981039346656037UL;
        foreach (var w in MemoryMarshal.Cast<byte, ulong>(recordBuf.AsSpan(0, length)))
            h = (h ^ w) * 1099511628211UL;
        return h;
    }

    static ulong CurveSignature(in ConnectionCurve c)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, c.P0);
        h = Mix(h, c.P1);
        h = Mix(h, c.P2);
        h = Mix(h, c.P3);
        return h;

        static ulong Mix(ulong h, Vector3 v)
        {
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.X)) * 1099511628211UL;
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(v.Y)) * 1099511628211UL;
            return (h ^ (uint)BitConverter.SingleToInt32Bits(v.Z)) * 1099511628211UL;
        }
    }

    enum RawStatus { Invalid, Ok, Torn }

    RawStatus ReadRawRecords(long page, out long embed, out WorldMapConnections header, out int length)
    {
        length = 0;
        if (!TryConnectionHeader(page, out embed, out header))
            return RawStatus.Invalid;
        var mem = GameController.Memory;
        int total = (int)(header.Count * RecordStride);
        if (recordBuf.Length < total)
            recordBuf = new byte[Math.Max(total, recordBuf.Length * 2)];
        for (long i = 0; i < header.Count; i += RecordChunk)
        {
            int n = (int)Math.Min(RecordChunk, header.Count - i);
            var target = recordBuf.AsSpan((int)i * RecordStride, n * RecordStride);
            long at = header.Records + i * RecordStride;
            if (mem is ExileCore2.Memory direct)
            {
                if (!direct.ReadMem<byte>((IntPtr)at, target))
                    return RawStatus.Torn;
            }
            else
                mem.ReadBytes(at, target.Length).CopyTo(target);
        }
        var after = mem.Read<WorldMapConnections>(embed);
        if (after.Records != header.Records || after.Count != header.Count)
            return RawStatus.Torn;
        length = total;
        return RawStatus.Ok;
    }

    List<ConnectionCurve> ReadConnectionRecords(long page)
    {
        var status = ReadRawRecords(page, out long embed, out var header, out int length);
        pendingCurveHash = 0;
        if (status == RawStatus.Invalid)
            return FallbackCurves();
        pendingCurveCount = header.Count;
        pendingCurveRecords = header.Records;
        recordScratch.Clear();
        if (status == RawStatus.Torn)
        {
            pendingCurveCount = -1;
            return recordScratch;
        }
        var raw = MemoryMarshal.Cast<byte, ConnectionRecord>(recordBuf.AsSpan(0, length));
        if (raw.Length == 0 || raw[0].BackPtr != embed)
            return FallbackCurves();
        pendingCurveHash = HashRecords(length);
        foreach (var r in raw)
            if (r.BackPtr == embed)
                recordScratch.Add(new ConnectionCurve(V3(r.P0), V3(r.P1), V3(r.P2), V3(r.P3), r.GameSegments));
        return recordScratch;

        List<ConnectionCurve> FallbackCurves()
        {
            if (!curveLayoutWarned)
                LogError("ExileMapsLite: native curve layout does not match ExileMapsLiteOffsets.cs, falling back to AtlasPanel.ConnectionCurves");
            curveLayoutWarned = true;
            return Atlas?.ConnectionCurves;
        }
    }

    static Vector3 V3(Vector4 v) => new(v.X, v.Y, v.Z);

    #endregion

    #region Bridge

    static readonly int[] NoInts = [];
    static readonly byte[] NoBytes = [];
    static readonly string[] NoStrings = [];
    static readonly uint[] NoUints = [];
    static readonly Vector2i[] NoCoords = [];
    static readonly Vector3[] NoPoints = [];
    static readonly int[] ZeroOffsets = [0];

    void RegisterBridge()
    {
        var bridge = GameController.PluginBridge;
        bridge.SaveMethod("ExileMapsLite.NodeScreenPos", (Func<Vector2i, Vector2?>)NodeScreenPos);
        bridge.SaveMethod("ExileMapsLite.Version", (Func<long>)(() => Settings.Enable ? cache.Version : 0));
        bridge.SaveMethod("ExileMapsLite.Count", (Func<int>)(() => Settings.Enable ? cache.Static.Count : 0));
        bridge.SaveMethod("ExileMapsLite.DynCount", (Func<int>)(() => Settings.Enable ? cache.Dyn.Count : 0));
        bridge.SaveMethod("ExileMapsLite.EdgeCount", (Func<int>)(() => Settings.Enable ? cache.Static.EdgeCount : 0));
        bridge.SaveMethod("ExileMapsLite.RegionCount", (Func<int>)(() => Settings.Enable ? cache.Static.RegionCount : 0));
        bridge.SaveMethod("ExileMapsLite.Coords", (Func<Vector2i[]>)(() => Settings.Enable ? cache.Static.Coord : NoCoords));
        bridge.SaveMethod("ExileMapsLite.Positions", (Func<Vector3[]>)(() => Settings.Enable ? cache.Static.Pos : NoPoints));
        bridge.SaveMethod("ExileMapsLite.Names", (Func<string[]>)(() => Settings.Enable ? cache.Static.Name : NoStrings));
        bridge.SaveMethod("ExileMapsLite.RegionOf", (Func<int[]>)(() => Settings.Enable ? cache.Static.Region : NoInts));
        bridge.SaveMethod("ExileMapsLite.MapRows", (Func<byte[]>)(() => Settings.Enable ? cache.Static.MapRow : NoBytes));
        bridge.SaveMethod("ExileMapsLite.States", (Func<byte[]>)(() => Settings.Enable ? cache.Dyn.State : NoBytes));
        bridge.SaveMethod("ExileMapsLite.RawFlagsOf", (Func<byte[]>)(() => Settings.Enable ? cache.Dyn.RawFlags : NoBytes));
        bridge.SaveMethod("ExileMapsLite.NodeFlags", (Func<byte[]>)(() => Settings.Enable ? cache.Dyn.Flags : NoBytes));
        bridge.SaveMethod("ExileMapsLite.ContentOffsets", (Func<int[]>)(() => Settings.Enable ? cache.Dyn.ContentOffset : ZeroOffsets));
        bridge.SaveMethod("ExileMapsLite.ContentIds", (Func<byte[]>)(() => Settings.Enable ? cache.Dyn.ContentId : NoBytes));
        bridge.SaveMethod("ExileMapsLite.ContentNames", (Func<string[]>)(() => ContentNames.ById));
        bridge.SaveMethod("ExileMapsLite.StatOffsets", (Func<int[]>)(() => Settings.Enable ? cache.Dyn.StatOffset : ZeroOffsets));
        bridge.SaveMethod("ExileMapsLite.StatIds", (Func<int[]>)(() => Settings.Enable ? cache.Dyn.StatId : NoInts));
        bridge.SaveMethod("ExileMapsLite.StatValues", (Func<int[]>)(() => Settings.Enable ? cache.Dyn.StatValue : NoInts));
        bridge.SaveMethod("ExileMapsLite.IdOf", (Func<Vector2i, int>)IdOf);
        bridge.SaveMethod("ExileMapsLite.AdjOffsets", (Func<int[]>)(() => Settings.Enable ? cache.Static.AdjOffset : ZeroOffsets));
        bridge.SaveMethod("ExileMapsLite.AdjEdges", (Func<int[]>)(() => Settings.Enable ? cache.Static.AdjEdge : NoInts));
        bridge.SaveMethod("ExileMapsLite.EdgeA", (Func<int[]>)(() => Settings.Enable ? cache.Static.EdgeA : NoInts));
        bridge.SaveMethod("ExileMapsLite.EdgeB", (Func<int[]>)(() => Settings.Enable ? cache.Static.EdgeB : NoInts));
        bridge.SaveMethod("ExileMapsLite.CurveOffsets", (Func<int[]>)(() => Settings.Enable ? cache.Static.EdgeCurveOffset : NoInts));
        bridge.SaveMethod("ExileMapsLite.CurvePoints", (Func<Vector3[]>)(() => Settings.Enable ? cache.Static.CurvePoints : NoPoints));
        bridge.SaveMethod("ExileMapsLite.RegionCoords", (Func<Vector2i[]>)(() => Settings.Enable ? cache.Static.RegionCoord : NoCoords));
        bridge.SaveMethod("ExileMapsLite.RegionSeeds", (Func<uint[]>)(() => Settings.Enable ? cache.Static.RegionSeed : NoUints));
        bridge.SaveMethod("ExileMapsLite.RegionTiers", (Func<byte[]>)(() => Settings.Enable ? cache.Static.RegionTier : NoBytes));
        bridge.SaveMethod("ExileMapsLite.BuildChanged", (Func<bool>)(() => Settings.Enable && cache.BuildChanged));
    }

    int IdOf(Vector2i coord)
    {
        if (!Settings.Enable)
            return -1;
        var st = cache.Static;
        return st.Index.TryGetValue(coord, out int i) && i < st.Count && (st.Flags[i] & NodeFlag.Dead) == 0 ? i : -1;
    }

    #endregion
}

#region Perf

internal static class AtlasPerf
{
    const int Slots = 60;

    sealed class Ring
    {
        public readonly long[] Ticks = new long[Slots];
        public int Next, Filled;
    }

    const string BytesKey = "render alloc";
    static readonly string[] Keys = ["static", "dyn", "extras", "style", "save", "load", "render", BytesKey];
    static readonly Dictionary<string, Ring> Rings = Create();

    static Dictionary<string, Ring> Create()
    {
        var d = new Dictionary<string, Ring>();
        foreach (var k in Keys)
            d[k] = new Ring();
        return d;
    }

    public static void Record(string key, long ticks)
    {
        if (!Rings.TryGetValue(key, out var r))
            return;
        int slot = r.Next;
        r.Ticks[slot] = ticks;
        r.Next = (slot + 1) % Slots;
        if (r.Filled < Slots)
            r.Filled++;
    }

    public static double Last(string key)
    {
        if (!Rings.TryGetValue(key, out var r) || r.Filled == 0)
            return 0;
        return Scale(key, r.Ticks[(r.Next + Slots - 1) % Slots]);
    }

    public static double Avg(string key)
    {
        if (!Rings.TryGetValue(key, out var r))
            return 0;
        int n = r.Filled;
        if (n == 0)
            return 0;
        long sum = 0;
        for (int i = 0; i < n; i++)
            sum += r.Ticks[i];
        return Scale(key, sum) / n;
    }

    public static void Draw()
    {
        foreach (var k in Keys)
            ImGui.TextUnformatted(k == BytesKey
                ? $"{k}: last {Last(k):0} B, avg {Avg(k):0} B"
                : $"{k}: last {Last(k):0.00} ms, avg {Avg(k):0.00} ms");
    }

    static double Scale(string key, long v) => key == BytesKey ? v : v * 1000.0 / Stopwatch.Frequency;
}

#endregion
