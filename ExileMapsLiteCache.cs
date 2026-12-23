using System.Drawing;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.FilesInMemory;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using GameOffsets2.Native;

namespace ExileMapsLite;

#region Cache

internal static class NodeFlag
{
    public const byte RawCleansed = 128;
    public const byte Live = 1;
    public const byte HasPos = 2;
    public const byte Ghost = 4;
    public const byte FromDisk = 8;
    public const byte Dead = 16;
    public const byte StaticGraph = 32;
    public const byte PosApprox = 64;
}

internal static class EdgeSource
{
    public const byte Connector = 1;
    public const byte Adjacency = 2;
    public const byte StaticGraph = 4;
}

internal sealed class StaticAtlas
{
    public int Count, EdgeCount, RegionCount, CurvePointCount, Version;
    public Vector2i[] Coord = [];
    public Vector3[] Pos = [];
    public int[] Region = [];
    public string[] Name = [], MapId = [], AreaId = [], BiomeId = [];
    public byte[] MapRow = [], Flags = [];
    public Dictionary<Vector2i, int> Index = [];
    public Vector2i[] RegionCoord = [];
    public uint[] RegionSeed = [];
    public byte[] RegionTier = [];
    public int[] EdgeA = [], EdgeB = [], EdgeCurveOffset = [];
    public byte[] EdgeSource = [];
    public Vector3[] CurvePoints = [];
    public int[] AdjOffset = [0], AdjEdge = [];

    public static readonly StaticAtlas Empty = new();
}

internal sealed class DynAtlas
{
    public int Count;
    public byte[] State = [], RawFlags = [], Flags = [];
    public int[] LastSeen = [], ModFp = [], ContentOffset = [0], StatOffset = [0], StatId = [], StatValue = [];
    public byte[] ContentId = [];

    public static readonly DynAtlas Empty = new();
}

internal sealed class AtlasCache
{
    public volatile StaticAtlas Static = StaticAtlas.Empty;
    public volatile DynAtlas Dyn = DynAtlas.Empty;
    public DynAtlas[] Ring = NewRing();
    public int StaticVersion, DynVersion;
    public volatile bool BuildChanged;

    DynAtlas previous;

    public long Version => Static.Count == 0 ? 0 : ((long)Volatile.Read(ref StaticVersion) << 32) | (uint)Volatile.Read(ref DynVersion);

    public void PublishStatic(StaticAtlas atlas)
    {
        int next = StaticVersion + 1;
        atlas.Version = next;
        Static = atlas;
        Volatile.Write(ref StaticVersion, next);
    }

    public void PublishDyn(DynAtlas atlas)
    {
        previous = Dyn;
        Dyn = atlas;
        Volatile.Write(ref DynVersion, DynVersion + 1);
    }

    public DynAtlas NextWriteBuffer()
    {
        var front = Dyn;
        var prev = previous;
        foreach (var buffer in Ring)
            if (!ReferenceEquals(buffer, front) && !ReferenceEquals(buffer, prev))
                return buffer;
        return Ring[0];
    }

    public List<DynAtlas> FreeBuffers()
    {
        var list = new List<DynAtlas>(Ring.Length);
        foreach (var buffer in Ring)
            if (!ReferenceEquals(buffer, Dyn) && !ReferenceEquals(buffer, previous))
                list.Add(buffer);
        return list;
    }

    public void Reset()
    {
        Static = StaticAtlas.Empty;
        Dyn = DynAtlas.Empty;
        previous = null;
        Ring = NewRing();
        BuildChanged = false;
    }

    static DynAtlas[] NewRing() => [new DynAtlas(), new DynAtlas(), new DynAtlas()];
}

#endregion

#region Builder

internal sealed class StaticBuilder
{
    readonly int baseCount, baseEdgeCount, baseRegionCount;
    int count, edgeCount, regionCount, curvePointCount;
    Vector2i[] coord, regionCoord;
    Vector3[] pos, curvePoints;
    int[] region, edgeA, edgeB, edgeCurveOffset;
    string[] name, mapId, areaId, biomeId;
    byte[] mapRow, flags, regionTier, edgeSource;
    uint[] regionSeed;
    readonly Dictionary<Vector2i, int> index;
    readonly Dictionary<Vector2i, int> regionIndex = [];
    readonly Dictionary<(int, int), int> edgeIndex = [];
    bool built;
    bool curveReplaced;
    int curveLength;
    bool nodesCloned, regionsCloned, edgeSourceCloned, edgeCurveCloned;

    public bool Changed { get; private set; }

    void Guard()
    {
        if (built)
            throw new InvalidOperationException("StaticBuilder is single-use");
    }

    public StaticBuilder(StaticAtlas from)
    {
        count = baseCount = from.Count;
        edgeCount = baseEdgeCount = from.EdgeCount;
        regionCount = baseRegionCount = from.RegionCount;
        curvePointCount = from.CurvePointCount;
        coord = from.Coord;
        pos = from.Pos;
        region = from.Region;
        name = from.Name;
        mapId = from.MapId;
        areaId = from.AreaId;
        biomeId = from.BiomeId;
        mapRow = from.MapRow;
        flags = from.Flags;
        regionCoord = from.RegionCoord;
        regionSeed = from.RegionSeed;
        regionTier = from.RegionTier;
        edgeA = from.EdgeA;
        edgeB = from.EdgeB;
        edgeCurveOffset = from.EdgeCurveOffset;
        edgeSource = from.EdgeSource;
        curvePoints = from.CurvePoints;
        index = new Dictionary<Vector2i, int>(from.Index);
        for (int r = 0; r < regionCount; r++)
            regionIndex[regionCoord[r]] = r;
        for (int e = 0; e < edgeCount; e++)
            edgeIndex[(edgeA[e], edgeB[e])] = e;
    }

    public static Vector2i RegionOf(Vector2i c) => new(c.X >> 4, c.Y >> 4);

    public int Count => count;

    public bool RegionInfo(Vector2i rc, out uint seed, out byte tier)
    {
        if (regionIndex.TryGetValue(rc, out var id))
        {
            seed = regionSeed[id];
            tier = regionTier[id];
            return true;
        }
        seed = 0;
        tier = 0;
        return false;
    }

    public bool HasCurve(int edge) => edgeCurveOffset[edge] >= 0;

    public void OrFlags(int id, byte bits)
    {
        Guard();
        if ((flags[id] & bits) == bits)
            return;
        if (id < baseCount && !nodesCloned)
            CloneNodes();
        flags[id] |= bits;
        Changed = true;
    }

    public bool Tombstone(int id)
    {
        Guard();
        if ((flags[id] & NodeFlag.Dead) != 0)
            return false;
        if (id < baseCount && !nodesCloned)
            CloneNodes();
        flags[id] |= NodeFlag.Dead;
        index.Remove(coord[id]);
        Changed = true;
        return true;
    }

    public int AddNode(Vector2i c, Vector3 p, string nodeName, string map, string area, string biome, byte row, bool ghost)
    {
        Guard();
        if (index.TryGetValue(c, out var existing))
            return existing;
        int id = count;
        if (id == coord.Length)
            GrowNodes();
        int regionId = RegionId(RegionOf(c), 0, 0);
        coord[id] = c;
        pos[id] = p;
        region[id] = regionId;
        name[id] = Intern(nodeName);
        mapId[id] = Intern(map);
        areaId[id] = Intern(area);
        biomeId[id] = Intern(biome);
        mapRow[id] = row;
        flags[id] = FlagsOf(p, ghost);
        index[c] = id;
        count++;
        Changed = true;
        return id;
    }

    public bool UpgradeNode(int id, Vector3 p, string nodeName, string map, string area, string biome, byte row, bool ghost)
    {
        Guard();
        nodeName = Intern(nodeName);
        map = Intern(map);
        area = Intern(area);
        biome = Intern(biome);
        byte newFlags = (byte)((flags[id] & ~(NodeFlag.Ghost | NodeFlag.HasPos)) | FlagsOf(p, ghost));
        if (pos[id] == p && ReferenceEquals(name[id], nodeName) && ReferenceEquals(mapId[id], map) && ReferenceEquals(areaId[id], area)
            && ReferenceEquals(biomeId[id], biome) && mapRow[id] == row && flags[id] == newFlags)
            return false;
        if (id < baseCount && !nodesCloned)
            CloneNodes();
        pos[id] = p;
        name[id] = nodeName;
        mapId[id] = map;
        areaId[id] = area;
        biomeId[id] = biome;
        mapRow[id] = row;
        flags[id] = newFlags;
        Changed = true;
        return true;
    }

    public int RegionId(Vector2i rc, uint seed, byte tier)
    {
        Guard();
        if (regionIndex.TryGetValue(rc, out var id))
        {
            if ((seed != 0 || tier != 0) && (regionSeed[id] != seed || regionTier[id] != tier))
            {
                if (id < baseRegionCount && !regionsCloned)
                    CloneRegions();
                regionSeed[id] = seed;
                regionTier[id] = tier;
                Changed = true;
            }
            return id;
        }
        id = regionCount;
        if (id == regionCoord.Length)
        {
            int cap = Math.Max(16, id * 2);
            Array.Resize(ref regionCoord, cap);
            Array.Resize(ref regionSeed, cap);
            Array.Resize(ref regionTier, cap);
            regionsCloned = true;
        }
        regionCoord[id] = rc;
        regionSeed[id] = seed;
        regionTier[id] = tier;
        regionIndex[rc] = id;
        regionCount++;
        Changed = true;
        return id;
    }

    public int AddEdge(int a, int b, byte source)
    {
        Guard();
        if (Less(coord[b], coord[a]))
            (a, b) = (b, a);
        if (edgeIndex.TryGetValue((a, b), out var existing))
        {
            if ((edgeSource[existing] & source) != source)
            {
                if (existing < baseEdgeCount && !edgeSourceCloned)
                {
                    edgeSource = (byte[])edgeSource.Clone();
                    edgeSourceCloned = true;
                }
                edgeSource[existing] |= source;
                Changed = true;
            }
            return existing;
        }
        int id = edgeCount;
        if (id == edgeA.Length)
        {
            int cap = Math.Max(64, id * 2);
            Array.Resize(ref edgeA, cap);
            Array.Resize(ref edgeB, cap);
            Array.Resize(ref edgeCurveOffset, cap);
            Array.Resize(ref edgeSource, cap);
            edgeSourceCloned = true;
            edgeCurveCloned = true;
        }
        edgeA[id] = a;
        edgeB[id] = b;
        edgeCurveOffset[id] = -1;
        edgeSource[id] = source;
        edgeIndex[(a, b)] = id;
        edgeCount++;
        Changed = true;
        return id;
    }

    public void SetCurve(int edge, Vector3[] pts)
    {
        Guard();
        curveLength = pts.Length;
        if (edgeCurveOffset[edge] >= 0)
            curveReplaced = true;
        int need = curvePointCount + pts.Length;
        if (need > curvePoints.Length)
            Array.Resize(ref curvePoints, Math.Max(need, Math.Max(512, curvePoints.Length * 2)));
        Array.Copy(pts, 0, curvePoints, curvePointCount, pts.Length);
        if (edge < baseEdgeCount && !edgeCurveCloned)
        {
            edgeCurveOffset = (int[])edgeCurveOffset.Clone();
            edgeCurveCloned = true;
        }
        edgeCurveOffset[edge] = curvePointCount;
        curvePointCount = need;
        Changed = true;
    }

    public StaticAtlas Build()
    {
        Guard();
        built = true;
        if (curveReplaced)
            CompactCurves();
        var adjOffset = new int[count + 1];
        for (int e = 0; e < edgeCount; e++)
        {
            if (((flags[edgeA[e]] | flags[edgeB[e]]) & NodeFlag.Dead) != 0)
                continue;
            adjOffset[edgeA[e] + 1]++;
            adjOffset[edgeB[e] + 1]++;
        }
        for (int i = 0; i < count; i++)
            adjOffset[i + 1] += adjOffset[i];
        var adjEdge = new int[adjOffset[count]];
        var cursor = new int[count];
        for (int e = 0; e < edgeCount; e++)
        {
            int a = edgeA[e], b = edgeB[e];
            if (((flags[a] | flags[b]) & NodeFlag.Dead) != 0)
                continue;
            adjEdge[adjOffset[a] + cursor[a]++] = e;
            adjEdge[adjOffset[b] + cursor[b]++] = e;
        }
        return new StaticAtlas
        {
            Count = count,
            EdgeCount = edgeCount,
            RegionCount = regionCount,
            CurvePointCount = curvePointCount,
            Coord = coord,
            Pos = pos,
            Region = region,
            Name = name,
            MapId = mapId,
            AreaId = areaId,
            BiomeId = biomeId,
            MapRow = mapRow,
            Flags = flags,
            Index = index,
            RegionCoord = regionCoord,
            RegionSeed = regionSeed,
            RegionTier = regionTier,
            EdgeA = edgeA,
            EdgeB = edgeB,
            EdgeCurveOffset = edgeCurveOffset,
            EdgeSource = edgeSource,
            CurvePoints = curvePoints,
            AdjOffset = adjOffset,
            AdjEdge = adjEdge,
        };
    }

    void CompactCurves()
    {
        int live = 0;
        for (int e = 0; e < edgeCount; e++)
            if (edgeCurveOffset[e] >= 0)
                live++;
        int livePoints = live * curveLength;
        if (curvePointCount - livePoints <= Math.Max(4096, livePoints))
            return;
        if (!edgeCurveCloned)
        {
            edgeCurveOffset = (int[])edgeCurveOffset.Clone();
            edgeCurveCloned = true;
        }
        var pool = new Vector3[Math.Max(512, livePoints + livePoints / 4)];
        int n = 0;
        for (int e = 0; e < edgeCount; e++)
        {
            int off = edgeCurveOffset[e];
            if (off < 0)
                continue;
            Array.Copy(curvePoints, off, pool, n, curveLength);
            edgeCurveOffset[e] = n;
            n += curveLength;
        }
        curvePoints = pool;
        curvePointCount = n;
    }

    void GrowNodes()
    {
        int cap = Math.Max(256, count * 2);
        Array.Resize(ref coord, cap);
        Array.Resize(ref pos, cap);
        Array.Resize(ref region, cap);
        Array.Resize(ref name, cap);
        Array.Resize(ref mapId, cap);
        Array.Resize(ref areaId, cap);
        Array.Resize(ref biomeId, cap);
        Array.Resize(ref mapRow, cap);
        Array.Resize(ref flags, cap);
        nodesCloned = true;
    }

    void CloneNodes()
    {
        pos = (Vector3[])pos.Clone();
        name = (string[])name.Clone();
        mapId = (string[])mapId.Clone();
        areaId = (string[])areaId.Clone();
        biomeId = (string[])biomeId.Clone();
        mapRow = (byte[])mapRow.Clone();
        flags = (byte[])flags.Clone();
        nodesCloned = true;
    }

    void CloneRegions()
    {
        regionSeed = (uint[])regionSeed.Clone();
        regionTier = (byte[])regionTier.Clone();
        regionsCloned = true;
    }

    static byte FlagsOf(Vector3 p, bool ghost) => (byte)((p != default ? NodeFlag.HasPos : 0) | (ghost ? NodeFlag.Ghost : 0));

    static bool Less(Vector2i x, Vector2i y) => x.X != y.X ? x.X < y.X : x.Y < y.Y;

    static string Intern(string s) => s == null ? null : string.Intern(s);
}

#endregion

#region Names

internal static class ContentNames
{
    public static string[] ById = [];
    public static ContentKind[] KindOfId = [];
    public static Dictionary<string, byte> RowOf = [];

    public static void Init(IEnumerable<(int Row, string Id)> rows)
    {
        var list = rows.ToList();
        int size = Math.Max(75, list.Count == 0 ? 0 : list.Max(r => r.Row) + 1);
        var ids = new string[size];
        var kinds = new ContentKind[size];
        var rowOf = new Dictionary<string, byte>(size);
        Array.Fill(kinds, ContentKind.Other);
        foreach (var (row, id) in list)
        {
            if (row < 0 || row >= size || row > byte.MaxValue || string.IsNullOrEmpty(id))
                continue;
            ids[row] = id;
            kinds[row] = ContentKinds.Of(id);
            rowOf[id] = (byte)row;
        }
        ById = ids;
        KindOfId = kinds;
        RowOf = rowOf;
    }

    static readonly Dictionary<int, string> IdOfStat = new()
    {
        [(int)GameStat.MapAtlasNodeHasBreach] = "Breach",
        [(int)GameStat.MapAtlasNodeHasDelirium] = "Delirium",
        [(int)GameStat.MapAtlasNodeHasRitual] = "Ritual",
        [(int)GameStat.MapAtlasNodeHasAbyss] = "Abyss",
        [(int)GameStat.MapAtlasNodeHasIncursion] = "Incursion",
    };

    public static void AddFromStats(List<(int Id, int Value)> stats, List<string> content)
    {
        foreach (var (stat, value) in stats)
            if (value != 0 && IdOfStat.TryGetValue(stat, out var id) && !content.Contains(id))
                content.Add(id);
    }
}

#endregion

#region States

internal enum NodeState : byte { Hidden, Locked, Unlocked, Visited }

internal enum ContentKind : byte { Boss, Breach, Delirium, Expedition, Ritual, Abyss, Other }

internal static class ContentKinds
{
    static readonly (string Match, ContentKind Kind)[] Table =
    [
        ("Boss", ContentKind.Boss),
        ("Breach", ContentKind.Breach),
        ("Delirium", ContentKind.Delirium),
        ("Expedition", ContentKind.Expedition),
        ("Ritual", ContentKind.Ritual),
        ("Abyss", ContentKind.Abyss),
    ];

    public static ContentKind Of(string id)
    {
        foreach (var (match, kind) in Table)
            if (id.Contains(match, StringComparison.OrdinalIgnoreCase))
                return kind;
        return ContentKind.Other;
    }
}

#endregion

#region Extras

internal readonly record struct NodeBox(int Node, Vector4 Box);

internal sealed record RenderExtras(Vector4[] IconBox, NodeBox[] Buttons)
{
    public static readonly RenderExtras Empty = new([], []);
}

#endregion

#region Styles

[Flags]
internal enum StyleField : ushort
{
    NodeColor = 1,
    Radius = 2,
    TextColor = 4,
    TextScale = 8,
    Outline = 16,
    OutlineOn = 32,
    Background = 64,
    BackgroundOn = 128,
    NodeVis = 256,
    NodeHidden = 512,
    LabelVis = 1024,
    LabelHidden = 2048,
}

internal struct ResolvedStyle
{
    public StyleField Mask;
    public Color NodeColor;
    public float Radius;
    public uint TextColor;
    public float TextScale;
    public uint OutlineColor;
    public uint BackgroundColor;
}

internal sealed class StyleResolver
{
    sealed class Cond
    {
        public ConditionType Type;
        public HashSet<string> Maps;
        public bool[] Contents;
        public int States;
    }

    sealed class Compiled
    {
        public StyleOverride Src;
        public bool Any;
        public readonly List<Cond> Conds = [];
    }

    public ResolvedStyle[] Styles = [];
    public int Count;
    public bool Any;

    public void Rebuild(CustomizationSettings settings, StaticAtlas st, DynAtlas dy)
    {
        int count = st.Count;
        if (Styles.Length < count)
            Styles = new ResolvedStyle[Math.Max(count, Styles.Length * 2)];
        else
            Array.Clear(Styles, 0, Styles.Length);
        Count = count;
        Any = false;

        var list = new List<Compiled>();
        foreach (var o in settings.Overrides)
        {
            var c = Compile(o);
            if (c != null)
                list.Add(c);
        }
        if (list.Count == 0)
            return;

        for (int i = 0; i < count; i++)
        {
            int state = i < dy.Count ? dy.State[i] : (int)NodeState.Hidden;
            int c0 = 0, c1 = 0;
            if (i < dy.Count)
            {
                c0 = dy.ContentOffset[i];
                c1 = dy.ContentOffset[i + 1];
                if (c1 > dy.ContentId.Length)
                    c1 = c0;
            }
            string mapId = i < st.MapId.Length ? st.MapId[i] : null;
            string name = i < st.Name.Length ? st.Name[i] : null;
            string key = string.IsNullOrEmpty(mapId) ? name : mapId;
            ref var rs = ref Styles[i];
            foreach (var c in list)
            {
                if (!Matches(c, key, state, dy, c0, c1))
                    continue;
                Apply(ref rs, c.Src);
            }
            if (rs.Mask != 0)
                Any = true;
        }
    }

    static Compiled Compile(StyleOverride o)
    {
        if (!o.Enabled)
            return null;
        var c = new Compiled { Src = o, Any = o.MatchAny && o.Conditions.Count > 0 };
        foreach (var cond in o.Conditions)
        {
            if (cond.Values == null || cond.Values.Count == 0)
            {
                if (c.Any)
                    continue;
                return null;
            }
            var k = new Cond { Type = cond.Type };
            switch (cond.Type)
            {
                case ConditionType.Map:
                    k.Maps = new HashSet<string>(cond.Values);
                    break;
                case ConditionType.Content:
                    var ids = new bool[256];
                    var kinds = ContentNames.KindOfId;
                    foreach (var v in cond.Values)
                    {
                        if (ContentNames.RowOf.TryGetValue(v, out byte row))
                            ids[row] = true;
                        if (Enum.TryParse<ContentKind>(v, true, out var kind))
                            for (int n = 0; n < kinds.Length && n < 256; n++)
                                if (kinds[n] == kind)
                                    ids[n] = true;
                    }
                    k.Contents = ids;
                    break;
                default:
                    foreach (var v in cond.Values)
                        if (Enum.TryParse<NodeState>(v, true, out var s))
                            k.States |= 1 << (int)s;
                    break;
            }
            c.Conds.Add(k);
        }
        return c.Any && c.Conds.Count == 0 ? null : c;
    }

    static bool Matches(Compiled c, string key, int state, DynAtlas dy, int c0, int c1)
    {
        foreach (var k in c.Conds)
        {
            bool hit = k.Type switch
            {
                ConditionType.Map => key != null && k.Maps.Contains(key),
                ConditionType.State => (k.States & (1 << state)) != 0,
                _ => HasContent(k.Contents, dy, c0, c1),
            };
            if (hit == c.Any)
                return hit;
        }
        return !c.Any;
    }

    static bool HasContent(bool[] ids, DynAtlas dy, int c0, int c1)
    {
        for (int j = c0; j < c1; j++)
            if (ids[dy.ContentId[j]])
                return true;
        return false;
    }

    static void Apply(ref ResolvedStyle rs, StyleOverride o)
    {
        if (o.NodeVisibility != 0)
        {
            rs.Mask |= StyleField.NodeVis;
            if (o.NodeVisibility == 2) rs.Mask |= StyleField.NodeHidden;
            else rs.Mask &= ~StyleField.NodeHidden;
        }
        if (o.LabelVisibility != 0)
        {
            rs.Mask |= StyleField.LabelVis;
            if (o.LabelVisibility == 2) rs.Mask |= StyleField.LabelHidden;
            else rs.Mask &= ~StyleField.LabelHidden;
        }
        if (o.SetNodeColor)
        {
            rs.NodeColor = Color.FromArgb(o.NodeColor);
            rs.Mask |= StyleField.NodeColor;
        }
        if (o.SetRadius)
        {
            rs.Radius = o.Radius;
            rs.Mask |= StyleField.Radius;
        }
        if (o.SetTextColor)
        {
            rs.TextColor = Color.FromArgb(o.TextColor).ToImgui();
            rs.Mask |= StyleField.TextColor;
        }
        if (o.SetTextScale)
        {
            rs.TextScale = MathF.Round(o.TextScale * 4f) / 4f;
            rs.Mask |= StyleField.TextScale;
        }
        if (o.SetOutline)
        {
            rs.OutlineColor = Color.FromArgb(o.OutlineColor).ToImgui();
            rs.Mask |= StyleField.Outline;
            if (o.Outline) rs.Mask |= StyleField.OutlineOn;
            else rs.Mask &= ~StyleField.OutlineOn;
        }
        if (o.SetBackground)
        {
            rs.BackgroundColor = Color.FromArgb(o.BackgroundColor).ToImgui();
            rs.Mask |= StyleField.Background;
            if (o.Background) rs.Mask |= StyleField.BackgroundOn;
            else rs.Mask &= ~StyleField.BackgroundOn;
        }
    }
}

#endregion

#region Spline

internal static class Spline
{
    public static Vector3[] Sample(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, int steps)
    {
        Coefficients(p0, p1, p2, p3, out var a, out var b, out var c, out var d);
        var pts = new Vector3[steps + 1];
        for (int s = 0; s <= steps; s++)
        {
            float t = (float)s / steps;
            pts[s] = ((a * t + b) * t + c) * t + d;
        }
        pts[0] = p1;
        pts[steps] = p2;
        return pts;
    }

    static void Coefficients(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, out Vector3 a, out Vector3 b, out Vector3 c, out Vector3 d)
    {
        const float eps = 5e-2f;
        Vector3 dp0 = p1 - p0, dp1 = p2 - p1, dp2 = p3 - p2;
        float dt0 = dp0.Length(), dt1 = dp1.Length(), dt2 = dp2.Length();
        d = p1;

        if (dt1 < eps) { a = b = c = Vector3.Zero; return; }

        Vector3 m1 = dt0 < eps ? Vector3.Zero : Vector3.Lerp(dp0 * (dt1 / dt0), dp1, dt0 / (dt0 + dt1));
        Vector3 m2 = dt2 < eps ? Vector3.Zero : Vector3.Lerp(dp1, dp2 * (dt1 / dt2), dt1 / (dt1 + dt2));

        if (dt0 < eps && dt2 < eps) { a = b = Vector3.Zero; c = dp1; return; }
        if (dt0 < eps) { a = Vector3.Zero; b = p1 - p2 + m2; c = -2f * p1 + 2f * p2 - m2; return; }
        if (dt2 < eps) { a = Vector3.Zero; b = -p1 + p2 - m1; c = m1; return; }

        a = 2f * p1 - 2f * p2 + m1 + m2;
        b = -3f * p1 + 3f * p2 - 2f * m1 - m2;
        c = m1;
    }
}

#endregion

#region Locks

internal enum LockState : byte
{
    Open,
    Locked,
    Unknown,
}

internal sealed class QuestLocks
{
    public const byte KindNone = 0;
    public const byte KindAbyssNorth = 1;
    public const byte KindAbyssSouth = 2;
    public const byte KindAbyssEast = 3;
    public const byte KindOther = 4;
    public const byte KindUnread = 255;

    public const string AbyssQuest = "EndgameLeagueAbyss";

    volatile byte[] kinds = [];
    int abyssState = -1;
    int revision;

    public int Revision => Volatile.Read(ref revision);

    public static byte KindOfMessage(string id)
    {
        if (string.IsNullOrEmpty(id))
            return KindNone;
        return id switch
        {
            "AbyssEndgameCrackInaccessibleNorth" => KindAbyssNorth,
            "AbyssEndgameCrackInaccessibleSouth" => KindAbyssSouth,
            "AbyssEndgameCrackInaccessibleEast" => KindAbyssEast,
            _ => KindOther,
        };
    }

    public byte KindOf(int id)
    {
        var k = kinds;
        return id >= 0 && id < k.Length ? k[id] : KindUnread;
    }

    public void SetKind(int id, byte kind)
    {
        if (id < 0)
            return;
        var k = kinds;
        if (id >= k.Length)
        {
            var grown = new byte[Math.Max(id + 1, Math.Max(256, k.Length * 2))];
            Array.Fill(grown, KindUnread);
            Array.Copy(k, grown, k.Length);
            kinds = k = grown;
        }
        if (k[id] == kind)
            return;
        k[id] = kind;
        Interlocked.Increment(ref revision);
    }

    public void SetAbyssState(int state)
    {
        if (Interlocked.Exchange(ref abyssState, state) != state)
            Interlocked.Increment(ref revision);
    }

    public void Reset()
    {
        kinds = [];
        Interlocked.Exchange(ref abyssState, -1);
        Interlocked.Increment(ref revision);
    }

    public LockState Of(int id)
    {
        var kind = KindOf(id);
        if (kind == KindNone)
            return LockState.Open;
        var s = Volatile.Read(ref abyssState);
        switch (kind)
        {
            case KindAbyssNorth:
                return s < 0 ? LockState.Unknown : s >= 27 ? LockState.Locked : LockState.Open;
            case KindAbyssSouth:
                return s < 0 ? LockState.Unknown : s >= 26 ? LockState.Locked : s <= 19 ? LockState.Open : LockState.Unknown;
            case KindAbyssEast:
                return s < 0 ? LockState.Unknown : s >= 17 ? LockState.Locked : s <= 14 ? LockState.Open : LockState.Unknown;
            default:
                return LockState.Unknown;
        }
    }

    public bool IsLocked(int id) => Of(id) == LockState.Locked;
}

#endregion

#region Mods

internal sealed class TinyMt32
{
    private const uint Mat1 = 0x8F7011EEu;
    private const uint Mat2 = 0xFC78FF1Fu;
    private const uint Tmat = 0x3793FDFFu;

    private readonly uint[] state = new uint[4];

    private static uint Mix1(uint x) => (x ^ (x >> 27)) * 1664525u;

    private static uint Mix2(uint x) => (x ^ (x >> 27)) * 1566083941u;

    public void InitByArray(params uint[] key)
    {
        state[0] = 0;
        state[1] = Mat1;
        state[2] = Mat2;
        state[3] = Tmat;

        uint r = Mix1(state[0] ^ state[1] ^ state[3]);
        state[1] += r;
        r += (uint)key.Length;
        state[2] += r;
        state[0] = r;

        int count = Math.Max(key.Length + 1, 8) - 1;
        int i = 1;
        int j = 0;

        for (; j < key.Length && j < count; j++, i = (i + 1) % 4)
        {
            r = Mix1(state[i] ^ state[(i + 1) % 4] ^ state[(i + 3) % 4]);
            state[(i + 1) % 4] += r;
            r += key[j] + (uint)i;
            state[(i + 2) % 4] += r;
            state[i] = r;
        }

        for (; j < count; j++, i = (i + 1) % 4)
        {
            r = Mix1(state[i] ^ state[(i + 1) % 4] ^ state[(i + 3) % 4]);
            state[(i + 1) % 4] += r;
            r += (uint)i;
            state[(i + 2) % 4] += r;
            state[i] = r;
        }

        for (int round = 0; round < 4; round++, i = (i + 1) % 4)
        {
            r = Mix2(state[i] + state[(i + 1) % 4] + state[(i + 3) % 4]);
            state[(i + 1) % 4] ^= r;
            r -= (uint)i;
            state[(i + 2) % 4] ^= r;
            state[i] = r;
        }

        for (int step = 0; step < 8; step++)
            Next();
    }

    public uint Next()
    {
        uint x = (state[0] & 0x7FFFFFFFu) ^ state[1] ^ state[2];
        uint y = state[3] ^ (state[3] << 1);
        uint next3 = y ^ x ^ (x >> 1);
        uint mask = (uint)(-(int)(next3 & 1));

        uint next0 = state[1];
        uint next2 = y ^ (next3 << 10) ^ (mask & Mat2);

        state[1] = state[2] ^ (mask & Mat1);
        state[0] = next0;
        state[2] = next2;
        state[3] = next3;

        uint tempered = next0 + (next2 >> 8);
        return next3 ^ tempered ^ ((uint)(-(int)(tempered & 1)) & Tmat);
    }

    public uint NextRange(uint range)
    {
        if (range <= 1)
            return 0;

        uint value;
        do
        {
            value = Next();
        }
        while (value / range >= uint.MaxValue / range && uint.MaxValue % range != range - 1);

        return value % range;
    }

    public int NextBoundedInclusive(int min, int max)
    {
        uint low = (uint)min ^ 0x80000000u;
        uint high = (uint)max ^ 0x80000000u;
        uint span = high - low;
        uint value = span == 0xFFFFFFFFu ? Next() : NextRange(span + 1);
        return (int)((value + low) ^ 0x80000000u);
    }
}

internal sealed class ModCollector
{
    public int[] Ids = new int[16];
    public int[] Values = new int[16];

    private readonly TinyMt32 rng = new();
    private readonly List<(int Id, int Value)> raw = new();
    private readonly Dictionary<int, int> totals = new();
    private readonly List<int> order = new();

    public int Fingerprint(NodeData nd, byte rawFlags)
    {
        if (nd.FingerprintFailed)
            throw new InvalidOperationException("fingerprint fields unreadable");
        int fp = HashCode.Combine(nd.Seed, nd.Tier, nd.MapRow, rawFlags,
            nd.FissureFamily, nd.FissureDepth, nd.Cleansed, nd.AreaAddress);
        return fp == 0 ? 1 : fp;
    }

    public int Collect(GameController gc, NodeData nd)
    {
        if (nd.FingerprintFailed)
            throw new InvalidOperationException("node fields unreadable");
        if (nd.DetailError != null)
            throw new InvalidOperationException(nd.DetailError);

        raw.Clear();

        foreach (var stat in nd.Stats)
            if (stat.Value != 0)
                raw.Add(stat);

        foreach (var mod in nd.AbyssMods)
            AddModStats(mod, false);

        if ((nd.RawState & 4) != 0)
        {
            var coord = nd.Coordinate;
            rng.InitByArray(nd.Seed, (uint)coord.X, (uint)coord.Y, nd.MapRow);

            int total = 0;
            ModsDat.ModRecord chosen = null;

            if (nd.Cleansed)
            {
                var rows = gc.Files.EndgameCleansedMods?.EntriesList;
                if (rows != null)
                    for (int i = 0; i < rows.Count; i++)
                        if (rows[i] != null)
                            PickWeighted(rows[i].Mod, rows[i].Weights, nd.Tier, ref total, ref chosen);
            }
            else
            {
                var rows = gc.Files.EndgameCorruptionMods?.EntriesList;
                if (rows != null)
                    for (int i = 0; i < rows.Count; i++)
                        if (rows[i] != null)
                            PickWeighted(rows[i].Mod, rows[i].Weights, nd.Tier, ref total, ref chosen);
            }

            if (chosen != null)
                AddModStats(chosen, true);
        }

        var area = nd.Area;
        if (area?.MapMods != null)
        {
            var coord = nd.Coordinate;
            foreach (var mod in area.MapMods)
            {
                rng.InitByArray(0, nd.Seed, (uint)coord.X, (uint)coord.Y, nd.MapRow);
                AddModStats(mod, true);
            }
        }

        var mapMods = gc.IngameState.ServerData.MapMods;
        if (mapMods != null && mapMods.TryGetValue(nd.Coordinate, out var ritualModList))
        {
            foreach (var itemMod in ritualModList)
            {
                var mod = itemMod?.ModRecord;
                if (mod != null)
                    AddModStats(mod, false);
            }
        }

        raw.AddRange(nd.ContentStats);

        totals.Clear();
        order.Clear();
        for (int i = 0; i < raw.Count; i++)
        {
            var (id, value) = raw[i];
            if (totals.TryGetValue(id, out var sum))
                totals[id] = sum + value;
            else
            {
                totals[id] = value;
                order.Add(id);
            }
        }

        int count = 0;
        for (int i = 0; i < order.Count; i++)
        {
            int id = order[i];
            int value = totals[id];
            if (value == 0)
                continue;

            if (count == Ids.Length)
            {
                Array.Resize(ref Ids, count * 2);
                Array.Resize(ref Values, count * 2);
            }

            Ids[count] = id;
            Values[count] = value;
            count++;
        }

        return count;
    }

    private void PickWeighted(ModsDat.ModRecord mod, List<int> weights, int tier, ref int total, ref ModsDat.ModRecord chosen)
    {
        if (weights == null || weights.Count == 0)
            return;

        int weight = weights[Math.Min(tier, weights.Count - 1)];
        if (weight <= 0)
            return;

        total += weight;
        if (rng.NextRange((uint)total) < weight)
            chosen = mod;
    }

    private void AddModStats(ModsDat.ModRecord mod, bool rolled)
    {
        if (mod?.StatNames == null || mod.StatRange == null)
            return;

        int n = Math.Min(mod.StatNames.Length, mod.StatRange.Length);
        for (int i = 0; i < n && mod.StatNames[i] != null; i++)
        {
            var range = mod.StatRange[i];
            int value = !rolled ? range.Max
                : range.Min == range.Max ? range.Min
                : rng.NextBoundedInclusive(range.Min, range.Max);

            if (!string.IsNullOrEmpty(mod.StatNames[i].Key))
                raw.Add(((int)mod.StatNames[i].MatchingStat, value));
        }
    }
}

#endregion

public partial class ExileMapsLite
{
    #region Static refresh

    internal readonly AtlasCache cache = new();
    readonly HashSet<Vector2i> seededRegions = [];
    readonly HashSet<(Vector2i, Vector2i)> curvedEdges = [];
    readonly Dictionary<(Vector2i, Vector2i), ulong> curveSig = [];
    readonly HashSet<(Vector2i, Vector2i)> curveSeen = [];
    readonly Dictionary<Vector3, Vector2i> posIndex = [];
    long lastCurveSyncMs;
    ulong lastCurveHash;
    int staticDescCount = -1;
    int staticPointCount = -1;
    int staticCurveNodeCount = -1;
    bool staticPending;
    readonly HashSet<string> staticErrors = [];

    readonly List<AtlasNodeRow> staticRows = [];
    readonly List<AtlasAdjRow> staticAdj = [];
    readonly NodeData staticNode = new();

    bool RefreshStatic(AtlasPanel atlas)
    {
        var reader = AtlasReaders.Current;
        int descCount = reader.NodeCount(atlas);
        int pointCount = reader.AdjacencyCount(atlas);
        var current = cache.Static;

        bool curvePending = curvedEdges.Count < current.EdgeCount && current.Count != staticCurveNodeCount;
        bool curveDue = CurveSyncDue(atlas);
        if (descCount == staticDescCount && pointCount == staticPointCount && !staticPending && !curvePending && !curveDue)
            return false;

        var builder = new StaticBuilder(current);
        var added = new Dictionary<Vector2i, int>();
        int total = current.Count;
        int edgeTotal = current.EdgeCount;
        bool pending = false;
        int curveNodeCount = staticCurveNodeCount;

        var newPos = new Dictionary<Vector3, Vector2i>();
        var newSeeded = new HashSet<Vector2i>();
        var newCurved = new HashSet<(Vector2i, Vector2i)>();
        var newSig = new Dictionary<(Vector2i, Vector2i), ulong>();

        bool PosLookup(Vector3 p, out Vector2i c) => newPos.TryGetValue(p, out c) || posIndex.TryGetValue(p, out c);

        var currentDyn = cache.Dyn;
        var dropped = new HashSet<int>();
        var check = diskCheck;

        bool IsFromDisk(int id) => id < currentDyn.Count && (currentDyn.Flags[id] & NodeFlag.FromDisk) != 0;

        int IdOf(Vector2i c) => current.Index.TryGetValue(c, out var i) && !dropped.Contains(i) ? i : added.TryGetValue(c, out i) ? i : -1;

        int GhostOf(Vector2i c)
        {
            int id = IdOf(c);
            if (id >= 0)
                return id;
            id = builder.AddNode(c, default, null, null, null, null, 0, true);
            added[c] = id;
            total++;
            return id;
        }

        bool NeedsRead(Vector2i c)
        {
            int id = IdOf(c);
            return !(id >= 0 && !IsFromDisk(id) && (current.Flags[id] & NodeFlag.Ghost) == 0 && current.Name[id] != null);
        }

        AtlasReaders.LastError = null;
        if (!reader.ReadNodes(atlas, staticRows, true, NeedsRead))
        {
            pending = true;
            if (AtlasReaders.LastError != null && staticErrors.Add(AtlasReaders.LastError))
                LogError($"ExileMapsLite static node read: {AtlasReaders.LastError}");
        }

        foreach (var d in staticRows)
        {
            try
            {
                var c = d.Coordinate;
                int id = IdOf(c);
                bool known = id >= 0;
                bool disk = known && IsFromDisk(id);
                if (known && !disk && (current.Flags[id] & NodeFlag.Ghost) == 0 && current.Name[id] != null)
                    continue;

                var pos = d.Position;
                if (d.Element == 0 || pos == Vector3.Zero)
                {
                    pending = true;
                    continue;
                }

                staticNode.Detail = false;
                staticNode.Identity = true;
                AtlasReaders.LastError = null;
                if (!reader.ReadNode(atlas, d, staticNode))
                {
                    if (AtlasReaders.LastError != null && staticErrors.Add(AtlasReaders.LastError))
                        LogError($"ExileMapsLite static node read: {AtlasReaders.LastError}");
                    pending = true;
                    continue;
                }

                string name = staticNode.AreaName;
                if (string.IsNullOrEmpty(name))
                {
                    name = null;
                    pending = true;
                }
                string map = staticNode.MapId;
                string areaId = staticNode.AreaId;
                string biome = staticNode.BiomeId;
                byte row = staticNode.MapRow;
                uint seed = staticNode.Seed;
                byte tier = staticNode.Tier;

                var rc = StaticBuilder.RegionOf(c);
                if (disk && check != null && check.Seen.Add(id) && (current.Flags[id] & NodeFlag.Ghost) == 0)
                {
                    check.Rows.TryGetValue(rc, out var tally);
                    check.Rows[rc] = (tally.Matched + 1, tally.Differ + (current.MapRow[id] != row ? 1 : 0));
                }

                if (known)
                    builder.UpgradeNode(id, pos, name, map, areaId, biome, row, false);
                else
                {
                    added[c] = builder.AddNode(c, pos, name, map, areaId, biome, row, false);
                    total++;
                }
                newPos[Round(pos)] = c;

                if ((seed != 0 || tier != 0) && !seededRegions.Contains(rc) && newSeeded.Add(rc))
                {
                    if (check != null && check.Seeds.Remove(rc, out var persisted) && (persisted.Seed != seed || persisted.Tier != tier))
                        check.Mismatched.Add(rc);
                    builder.RegionId(rc, seed, tier);
                }
            }
            catch (Exception ex)
            {
                pending = true;
                if (staticErrors.Add(ex.Message))
                    LogError($"ExileMapsLite static node read: {ex.Message}");
            }
        }

        if (check != null)
            ApplyStale(builder, current, currentDyn, check, dropped);

        if (!reader.ReadAdjacency(atlas, staticAdj))
            pending = true;

        foreach (var set in staticAdj)
        {
            if (set.Source == default || set.Targets == null)
                continue;
            int a = -1;
            foreach (var target in set.Targets)
            {
                if (target == default)
                    continue;
                if (a < 0)
                    a = GhostOf(set.Source);
                int e = builder.AddEdge(a, GhostOf(target), EdgeSource.Adjacency);
                if (e >= edgeTotal)
                    edgeTotal = e + 1;
            }
        }

        bool curveSynced = false;
        if (curveDue || (curvedEdges.Count < edgeTotal && total != staticCurveNodeCount))
        {
            var records = ReadConnectionRecords(atlas);
            curveNodeCount = total;
            curveSynced = true;
            if (records is { Count: > 0 })
            {
                curveSeen.Clear();
                foreach (var r in records)
                {
                    if (r.Segments < 2 || !PosLookup(Round(r.P1), out var ca) || !PosLookup(Round(r.P2), out var cb))
                        continue;
                    var key = EdgeKey(ca, cb);
                    if (!curveSeen.Add(key))
                        continue;
                    ulong sig = CurveSignature(r);
                    if (curveSig.TryGetValue(key, out var known) && known == sig)
                        continue;
                    int ia = IdOf(ca), ib = IdOf(cb);
                    if (ia < 0 || ib < 0)
                        continue;
                    int e = builder.AddEdge(ia, ib, EdgeSource.Connector);
                    if (e >= edgeTotal)
                        edgeTotal = e + 1;
                    var pts = Spline.Sample(r.P0, r.P1, r.P2, r.P3, CurveSteps);
                    if (key.Item1 != ca)
                        Array.Reverse(pts);
                    builder.SetCurve(e, pts);
                    newCurved.Add(key);
                    newSig[key] = sig;
                }
            }
        }

        bool changed = builder.Changed;
        if (changed)
        {
            string leagueNow = League();
            string bound = boundLeague;
            if (string.IsNullOrEmpty(bound))
            {
                if (!string.IsNullOrEmpty(leagueNow))
                    boundLeague = leagueNow;
            }
            else if (string.IsNullOrEmpty(leagueNow) || leagueNow != bound)
            {
                leagueCheck = true;
                return false;
            }
            cache.PublishStatic(builder.Build());
        }
        if (check is { PendingApplied: >= 0 })
        {
            check.Applied = check.PendingApplied;
            check.AppliedAll |= check.PendingAll;
            check.PendingApplied = -1;
            check.PendingAll = false;
        }
        foreach (var kv in newPos)
            posIndex[kv.Key] = kv.Value;
        seededRegions.UnionWith(newSeeded);
        curvedEdges.UnionWith(newCurved);
        foreach (var kv in newSig)
            curveSig[kv.Key] = kv.Value;
        if (curveSynced)
        {
            lastCurveSyncMs = Environment.TickCount64;
            lastCurveHash = pendingCurveHash;
        }
        staticDescCount = descCount;
        staticPointCount = pointCount;
        staticPending = pending;
        staticCurveNodeCount = curveNodeCount;
        return changed;
    }

    #endregion

    #region Dynamic refresh

    const byte StaticFlagMask = NodeFlag.HasPos | NodeFlag.Ghost | NodeFlag.Dead;

    readonly HashSet<string> dynErrors = [];
    readonly HashSet<string> unknownContent = [];
    readonly ModCollector modCollector = new();
    internal readonly QuestLocks locks = new();
    AtlasNodeRow[] liveRows = [];
    readonly List<AtlasNodeRow> dynRows = [];
    readonly NodeData dynNode = new();
    bool[] skipped = [];

    void LogOnce(string message)
    {
        if (dynErrors.Add(message))
            LogError(message);
    }

    void InitContentNames()
    {
        var entries = GameController.Files.EndgameMapContent.EntriesList;
        if (entries == null || entries.Count == 0)
            return;
        var rows = new List<(int, string)>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
            rows.Add((i, entries[i]?.Id));
        ContentNames.Init(rows);
    }

    static void EnsureNodeCapacity(DynAtlas d, int count)
    {
        if (d.State.Length < count)
        {
            int cap = Math.Max(count, Math.Max(256, d.State.Length * 2));
            Array.Resize(ref d.State, cap);
            Array.Resize(ref d.RawFlags, cap);
            Array.Resize(ref d.Flags, cap);
            Array.Resize(ref d.LastSeen, cap);
            Array.Resize(ref d.ModFp, cap);
        }
        if (d.ContentOffset.Length < count + 1)
            Array.Resize(ref d.ContentOffset, Math.Max(count + 1, Math.Max(257, d.ContentOffset.Length * 2)));
        if (d.StatOffset.Length < count + 1)
            Array.Resize(ref d.StatOffset, Math.Max(count + 1, Math.Max(257, d.StatOffset.Length * 2)));
    }

    static void EnsureContentCapacity(DynAtlas d, int need)
    {
        if (d.ContentId.Length < need)
            Array.Resize(ref d.ContentId, Math.Max(need, Math.Max(512, d.ContentId.Length * 2)));
    }

    static void EnsureStatCapacity(DynAtlas d, int need)
    {
        if (d.StatId.Length < need)
        {
            int cap = Math.Max(need, Math.Max(512, d.StatId.Length * 2));
            Array.Resize(ref d.StatId, cap);
            Array.Resize(ref d.StatValue, cap);
        }
    }

    static void CarryValues(DynAtlas back, DynAtlas front, int i, ref int cc, ref int sc)
    {
        int fc0 = front.ContentOffset[i], fc1 = front.ContentOffset[i + 1];
        if (fc1 > fc0)
        {
            EnsureContentCapacity(back, cc + fc1 - fc0);
            Array.Copy(front.ContentId, fc0, back.ContentId, cc, fc1 - fc0);
            cc += fc1 - fc0;
        }
        int fs0 = front.StatOffset[i], fs1 = front.StatOffset[i + 1];
        if (fs1 > fs0)
        {
            EnsureStatCapacity(back, sc + fs1 - fs0);
            Array.Copy(front.StatId, fs0, back.StatId, sc, fs1 - fs0);
            Array.Copy(front.StatValue, fs0, back.StatValue, sc, fs1 - fs0);
            sc += fs1 - fs0;
        }
    }

    volatile bool fullDyn = true;

    int ReadQuestState(string questId)
    {
        try
        {
            var states = GameController.IngameState.IngameUi.QuestStates;
            if (states == null)
                return -1;
            foreach (var kv in states)
                if (kv.Key?.Id == questId && kv.Value != null)
                    return kv.Value.QuestStateId;
        }
        catch (Exception ex)
        {
            LogOnce($"ExileMapsLite quest state read: {ex.Message}");
        }
        return -1;
    }

    bool RefreshDynamic(AtlasPanel atlas)
    {
        var st = cache.Static;
        int count = st.Count;
        if (count == 0)
            return false;
        if (ContentNames.RowOf.Count == 0)
            InitContentNames();

        var front = cache.Dyn;
        var back = cache.NextWriteBuffer();
        EnsureNodeCapacity(back, count);

        var reader = AtlasReaders.Current;
        if (liveRows.Length < count)
            liveRows = new AtlasNodeRow[Math.Max(count, liveRows.Length * 2)];
        if (skipped.Length < count)
            skipped = new bool[Math.Max(count, skipped.Length * 2)];

        locks.SetAbyssState(ReadQuestState(QuestLocks.AbyssQuest));
        bool changed = front.Count != count;
        int cc = 0, sc = 0;
        bool shown = atlas.IsVisible;
        var cam = atlas.Camera?.Snapshot;
        var win = lastWindowSize;
        bool windowed = !Settings.Performance.LoadOffscreenStates && cam != null && win.X > 0 && win.Y > 0;
        float vx0 = -(win.X * MeasureMarginFraction + MeasureMarginPx), vx1 = win.X - vx0;
        float vy0 = -(win.Y * MeasureMarginFraction + MeasureMarginPx), vy1 = win.Y - vy0;
        int nowMin = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60);

        try
        {
            bool OffWindow(int idx)
            {
                if (!windowed || (st.Flags[idx] & NodeFlag.HasPos) == 0)
                    return false;
                var p = cam.WorldToScreen(st.Pos[idx]);
                return p.X < vx0 || p.X > vx1 || p.Y < vy0 || p.Y > vy1;
            }

            AtlasReaders.LastError = null;
            bool rowsOk = reader.ReadNodes(atlas, dynRows, false, c => st.Index.TryGetValue(c, out int wi) && !OffWindow(wi));
            if (!rowsOk && AtlasReaders.LastError != null)
                LogOnce($"ExileMapsLite dyn description read: {AtlasReaders.LastError}");
            if (!rowsOk && dynRows.Count == 0)
                return false;
            foreach (var d in dynRows)
            {
                try
                {
                    if (!st.Index.TryGetValue(d.Coordinate, out int idx))
                        continue;
                    if (OffWindow(idx))
                    {
                        skipped[idx] = true;
                        continue;
                    }
                    if (d.Element != 0)
                        liveRows[idx] = d;
                }
                catch (Exception ex)
                {
                    LogOnce($"ExileMapsLite dyn description read: {ex.Message}");
                }
            }

            back.ContentOffset[0] = 0;
            back.StatOffset[0] = 0;
            for (int i = 0; i < count; i++)
            {
                int cStart = cc, sStart = sc;
                byte staticFlags = (byte)(st.Flags[i] & StaticFlagMask);
                bool hasFront = i < front.Count;
                bool live = false;
                var nodeRow = liveRows[i];
                NodeData nd = null;
                if (nodeRow.Element != 0)
                {
                    try
                    {
                        dynNode.Detail = false;
                        if (reader.ReadNode(atlas, nodeRow, dynNode))
                            nd = dynNode;
                    }
                    catch (Exception ex)
                    {
                        LogOnce($"ExileMapsLite dyn node read: {ex.Message}");
                    }
                }
                if (nd != null)
                {
                    try
                    {
                        byte state = (byte)StateOf(atlas, nodeRow.Element, nd, shown);
                        byte raw = (byte)(nd.RawState | (nd.Cleansed ? NodeFlag.RawCleansed : 0));
                        if (locks.KindOf(i) == QuestLocks.KindUnread)
                            locks.SetKind(i, reader.ReadLockKind(atlas, nodeRow));

                        int fp = 0;
                        try
                        {
                            fp = modCollector.Fingerprint(nd, raw);
                        }
                        catch (Exception ex)
                        {
                            LogOnce($"ExileMapsLite mod fingerprint: {ex.Message}");
                        }
                        bool full = fullDyn || !hasFront || (front.Flags[i] & NodeFlag.Live) == 0 || state != front.State[i] || raw != front.RawFlags[i] || fp == 0 || fp != front.ModFp[i];
                        if (!full)
                            CarryValues(back, front, i, ref cc, ref sc);
                        else
                        {
                            dynNode.Detail = true;
                            if (!reader.ReadNode(atlas, nodeRow, dynNode))
                                throw new InvalidOperationException("node detail read failed");
                            var content = dynNode.ContentIds;
                            ContentNames.AddFromStats(dynNode.Stats, content);
                            if (ContentNames.RowOf.Count > 0)
                                for (int k = 0; k < content.Count; k++)
                                {
                                    string id = content[k];
                                    if (ContentNames.RowOf.TryGetValue(id, out byte row))
                                    {
                                        EnsureContentCapacity(back, cc + 1);
                                        back.ContentId[cc++] = row;
                                    }
                                    else if (unknownContent.Add(id))
                                        LogError($"ExileMapsLite unknown content id '{id}'");
                                }

                            int statStart = sc;
                            try
                            {
                                int n = modCollector.Collect(GameController, dynNode);
                                if (n > 0)
                                {
                                    EnsureStatCapacity(back, sc + n);
                                    Array.Copy(modCollector.Ids, 0, back.StatId, sc, n);
                                    Array.Copy(modCollector.Values, 0, back.StatValue, sc, n);
                                    sc += n;
                                }
                            }
                            catch (Exception ex)
                            {
                                sc = statStart;
                                fp = 0;
                                LogOnce($"ExileMapsLite mod collect: {ex.Message}");
                            }
                        }

                        back.ModFp[i] = fp;
                        back.State[i] = state;
                        back.RawFlags[i] = raw;
                        bool stillDisk = hasFront && (front.Flags[i] & NodeFlag.FromDisk) != 0 && diskCheck != null && !diskCheck.Seen.Contains(i) && (staticFlags & NodeFlag.Dead) == 0;
                        back.Flags[i] = (byte)(staticFlags | NodeFlag.Live | (stillDisk ? NodeFlag.FromDisk : 0));
                        back.LastSeen[i] = nowMin;
                        live = true;
                    }
                    catch (Exception ex)
                    {
                        cc = cStart;
                        sc = sStart;
                        LogOnce($"ExileMapsLite dyn node read: {ex.Message}");
                    }
                }

                if (!live)
                {
                    if (hasFront)
                    {
                        back.State[i] = front.State[i];
                        back.RawFlags[i] = front.RawFlags[i];
                        back.LastSeen[i] = front.LastSeen[i];
                        back.ModFp[i] = front.ModFp[i];
                        byte carried = (byte)(front.Flags[i] & ~(NodeFlag.Live | StaticFlagMask));
                        if ((staticFlags & NodeFlag.Dead) != 0)
                            carried &= unchecked((byte)~NodeFlag.FromDisk);
                        back.Flags[i] = (byte)(carried | staticFlags);
                        CarryValues(back, front, i, ref cc, ref sc);
                    }
                    else
                    {
                        back.State[i] = 0;
                        back.RawFlags[i] = 0;
                        back.LastSeen[i] = 0;
                        back.ModFp[i] = 0;
                        back.Flags[i] = staticFlags;
                    }
                    if (skipped[i] && hasFront)
                        back.Flags[i] |= (byte)(front.Flags[i] & NodeFlag.Live);
                }

                back.ContentOffset[i + 1] = cc;
                back.StatOffset[i + 1] = sc;

                if (!changed)
                {
                    int fc0 = front.ContentOffset[i], fs0 = front.StatOffset[i];
                    int clen = cc - cStart, slen = sc - sStart;
                    if (back.State[i] != front.State[i] || back.RawFlags[i] != front.RawFlags[i] || back.Flags[i] != front.Flags[i] || back.ModFp[i] != front.ModFp[i]
                        || clen != front.ContentOffset[i + 1] - fc0 || slen != front.StatOffset[i + 1] - fs0)
                        changed = true;
                    else
                    {
                        for (int k = 0; k < clen && !changed; k++)
                            changed = back.ContentId[cStart + k] != front.ContentId[fc0 + k];
                        for (int k = 0; k < slen && !changed; k++)
                            changed = back.StatId[sStart + k] != front.StatId[fs0 + k] || back.StatValue[sStart + k] != front.StatValue[fs0 + k];
                    }
                }
            }
        }
        finally
        {
            Array.Clear(liveRows);
            Array.Clear(skipped);
        }

        fullDyn = false;
        if (!changed)
            return false;

        back.Count = count;
        cache.PublishDyn(back);
        return true;
    }

    #endregion
}
