using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ExileCore2;
using GameOffsets2.Native;

namespace ExileMapsLite;

public partial class ExileMapsLite
{
    #region Save

    const ushort FormatVersion = 1;
    const ushort SectionNodes = 1;
    const ushort SectionStrings = 2;
    const ushort SectionRegions = 3;
    const ushort SectionEdges = 4;
    const ushort SectionCurves = 5;
    const ushort SectionStats = 6;
    const ushort SectionAccount = 7;
    const ushort SectionContent = 8;
    const long ForgetWindowMs = 5000;
    const byte PersistedFlagMask = NodeFlag.HasPos | NodeFlag.Ghost | NodeFlag.PosApprox;

    int saving;
    volatile bool leagueCheck;
    volatile string boundLeague;
    long lastSavedVersion;
    long forgetArmedUntil;
    bool atlasWasVisible;
    string gameBuildCache;
    readonly HashSet<string> diskErrors = [];

    string League()
    {
        try
        {
            return GameController?.IngameState?.ServerData?.League;
        }
        catch
        {
            return null;
        }
    }

    string CachePath() => CachePathFor(League());

    string CachePathFor(string league)
    {
        string dir = ConfigDirectory;
        if (string.IsNullOrEmpty(dir) || string.IsNullOrWhiteSpace(league))
            return null;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(league.Length);
        foreach (char c in league)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return Path.Combine(dir, $"atlas-{sb}.emlc");
    }

    string GameBuild()
    {
        if (gameBuildCache != null)
            return gameBuildCache;
        string build;
        try
        {
            var info = new FileInfo(GameController.Memory.Process.MainModule.FileName);
            build = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception e)
        {
            LogDiskOnce($"ExileMapsLite game build: {e.Message}");
            build = typeof(GameController).Assembly.GetName().Version?.ToString() ?? "unknown";
        }
        gameBuildCache = build;
        return build;
    }

    void LogDiskOnce(string message)
    {
        bool first;
        lock (diskErrors)
            first = diskErrors.Add(message);
        if (first)
            LogError(message);
    }

    void TrySave(bool wait)
    {
        if (!Settings.Cache.SaveOnClose || saveBlocked || loading || pendingLoad != null || cache.Version == Volatile.Read(ref lastSavedVersion) || CachePathFor(boundLeague) == null)
            return;
        if (Interlocked.CompareExchange(ref saving, 1, 0) != 0)
            return;
        if (wait)
            RunSave();
        else
            Task.Run(RunSave);
    }

    void RunSave()
    {
        try
        {
            long t = Stopwatch.GetTimestamp();
            SaveCache();
            AtlasPerf.Record("save", Stopwatch.GetTimestamp() - t);
        }
        catch (Exception e)
        {
            LogDiskOnce($"ExileMapsLite save: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref saving, 0);
        }
    }

    int boundAtlasId;

    bool CheckLeague()
    {
        string live = League();
        string bound = boundLeague;
        int liveId = AtlasReaders.Current.AtlasId(Atlas);
        if (liveId != 0 && boundAtlasId == 0)
            boundAtlasId = liveId;
        bool idChanged = liveId != 0 && liveId != boundAtlasId;
        if (string.IsNullOrEmpty(live))
            return string.IsNullOrEmpty(bound);
        if (!idChanged && (string.IsNullOrEmpty(bound) || live == bound))
            return true;
        if (Volatile.Read(ref saving) != 0)
            return false;
        if (idChanged)
        {
            LogError($"ExileMapsLite: atlas id changed {boundAtlasId} -> {liveId}, resetting the in-memory cache");
            boundAtlasId = liveId;
        }
        else
        {
            TrySave(true);
            boundAtlasId = 0;
        }
        cache.Reset();
        seededRegions.Clear();
        curvedEdges.Clear();
        curveSig.Clear();
        lastCurveCount = -1;
        lastCurveSyncMs = 0;
        posIndex.Clear();
        staticDescCount = -1;
        staticPointCount = -1;
        staticCurveNodeCount = -1;
        staticPending = false;
        extras = RenderExtras.Empty;
        lastDescriptionCount = -1;
        lastRefreshMs = 0;
        Volatile.Write(ref lastSavedVersion, 0);
        boundLeague = null;
        ResetLoadState();
        return true;
    }

    public override void OnUnload()
    {
        memoryClosed = true;
        ShutdownMemory();
        ShutdownModules();
        SpinWait.SpinUntil(() => Volatile.Read(ref saving) == 0, 2000);
        TrySave(true);
        base.OnUnload();
    }

    void OnForgetPressed()
    {
        long now = Environment.TickCount64;
        if (now > forgetArmedUntil)
        {
            forgetArmedUntil = now + ForgetWindowMs;
            LogMessage("ExileMapsLite: press Forget again within 5 seconds to delete the saved cache");
            return;
        }
        forgetArmedUntil = 0;
        string path = CachePath();
        if (path == null)
        {
            LogMessage("ExileMapsLite: no saved cache path yet (league unknown)");
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                saveBlocked = false;
                LogMessage($"ExileMapsLite: deleted {path}");
            }
            else
                LogMessage($"ExileMapsLite: no saved cache at {path}");
        }
        catch (Exception e)
        {
            LogError($"ExileMapsLite forget: {e.Message}");
        }
    }

    void SaveCache()
    {
        string league = boundLeague;
        string path = CachePathFor(league);
        if (path == null)
            return;
        var existing = ExistingFileState(path);
        if (existing == ExistingFile.TooNew)
        {
            saveBlocked = true;
            LogDiskOnce("ExileMapsLite save skipped: the saved cache file has a newer format version");
            return;
        }
        if (existing == ExistingFile.Unreadable)
        {
            LogDiskOnce("ExileMapsLite save skipped: could not read the existing cache header, will retry");
            return;
        }
        long version = cache.Version;
        var s = cache.Static;
        var d = cache.Dyn;
        if (s.Count == 0 || d.Count == 0)
            return;

        byte[] data = BuildCacheFile(s, d, GameBuild(), league);
        Directory.CreateDirectory(ConfigDirectory);
        string tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(true);
            }
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
            }
            throw;
        }
        Volatile.Write(ref lastSavedVersion, version);
    }

    enum ExistingFile { Ok, TooNew, Unreadable }

    static ExistingFile ExistingFileState(string path)
    {
        try
        {
            if (!File.Exists(path))
                return ExistingFile.Ok;
            Span<byte> head = stackalloc byte[6];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(head) < 6 || !head[..4].SequenceEqual("EMLC"u8))
                return ExistingFile.Ok;
            return BitConverter.ToUInt16(head[4..]) > FormatVersion ? ExistingFile.TooNew : ExistingFile.Ok;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return ExistingFile.Ok;
        }
        catch
        {
            return ExistingFile.Unreadable;
        }
    }

    byte[] BuildCacheFile(StaticAtlas s, DynAtlas d, string build, string league)
    {
        int n = s.Count;
        int dc = Math.Min(Math.Min(d.Count, n), Math.Min(Math.Min(d.State.Length, d.RawFlags.Length), Math.Min(d.Flags.Length, d.LastSeen.Length)));
        dc = Math.Max(0, Math.Min(dc, Math.Min(d.ContentOffset.Length, d.StatOffset.Length) - 1));
        var dState = new byte[dc];
        var dRaw = new byte[dc];
        var dFlags = new byte[dc];
        var dSeen = new int[dc];
        var dContentOff = new int[dc + 1];
        var dStatOff = new int[dc + 1];
        Array.Copy(d.State, dState, dc);
        Array.Copy(d.RawFlags, dRaw, dc);
        Array.Copy(d.Flags, dFlags, dc);
        Array.Copy(d.LastSeen, dSeen, dc);
        Array.Copy(d.ContentOffset, dContentOff, dc + 1);
        Array.Copy(d.StatOffset, dStatOff, dc + 1);
        var dContentId = new byte[dContentOff[dc]];
        var dStatId = new int[dStatOff[dc]];
        var dStatValue = new int[dStatOff[dc]];
        Array.Copy(d.ContentId, dContentId, dContentId.Length);
        Array.Copy(d.StatId, dStatId, dStatId.Length);
        Array.Copy(d.StatValue, dStatValue, dStatValue.Length);

        var remap = new int[n];
        int k = 0;
        for (int i = 0; i < n; i++)
        {
            byte f = (byte)(s.Flags[i] | (i < dc ? dFlags[i] : 0));
            bool keep = (f & NodeFlag.Dead) == 0 && ((f & NodeFlag.StaticGraph) == 0 || (f & NodeFlag.Live) != 0);
            remap[i] = keep ? k++ : -1;
        }

        var strings = new List<string>();
        var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int Idx(string v)
        {
            if (v == null)
                return -1;
            if (!stringIndex.TryGetValue(v, out int id))
            {
                id = strings.Count;
                strings.Add(v);
                stringIndex[v] = id;
            }
            return id;
        }

        int nowMin = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60);
        var xy = new int[k * 2];
        var pos = new Vector3[k];
        var mapRow = new byte[k];
        var region = new int[k];
        var nameIdx = new int[k];
        var mapIdx = new int[k];
        var areaIdx = new int[k];
        var biomeIdx = new int[k];
        var state = new byte[k];
        var raw = new byte[k];
        var flagsOut = new byte[k];
        var seen = new int[k];
        var contentOff = new int[k + 1];
        var statOff = new int[k + 1];
        for (int i = 0; i < n; i++)
        {
            int id = remap[i];
            if (id < 0)
                continue;
            bool hasDyn = i < dc;
            byte f = (byte)(s.Flags[i] | (hasDyn ? dFlags[i] : 0));
            xy[id * 2] = s.Coord[i].X;
            xy[id * 2 + 1] = s.Coord[i].Y;
            pos[id] = s.Pos[i];
            mapRow[id] = s.MapRow[i];
            region[id] = s.Region[i];
            nameIdx[id] = Idx(s.Name[i]);
            mapIdx[id] = Idx(s.MapId[i]);
            areaIdx[id] = Idx(s.AreaId[i]);
            biomeIdx[id] = Idx(s.BiomeId[i]);
            state[id] = hasDyn ? dState[i] : (byte)0;
            raw[id] = hasDyn ? dRaw[i] : (byte)0;
            flagsOut[id] = (byte)(f & PersistedFlagMask);
            seen[id] = hasDyn && (dFlags[i] & NodeFlag.Live) != 0 ? nowMin : hasDyn ? dSeen[i] : 0;
            contentOff[id + 1] = hasDyn ? dContentOff[i + 1] - dContentOff[i] : 0;
            statOff[id + 1] = hasDyn ? dStatOff[i + 1] - dStatOff[i] : 0;
        }
        for (int id = 0; id < k; id++)
        {
            contentOff[id + 1] += contentOff[id];
            statOff[id + 1] += statOff[id];
        }
        var contentIds = new byte[contentOff[k]];
        var statIds = new int[statOff[k]];
        var statValues = new int[statOff[k]];
        for (int i = 0; i < dc; i++)
        {
            int id = remap[i];
            if (id < 0)
                continue;
            Array.Copy(dContentId, dContentOff[i], contentIds, contentOff[id], dContentOff[i + 1] - dContentOff[i]);
            Array.Copy(dStatId, dStatOff[i], statIds, statOff[id], dStatOff[i + 1] - dStatOff[i]);
            Array.Copy(dStatValue, dStatOff[i], statValues, statOff[id], dStatOff[i + 1] - dStatOff[i]);
        }

        int ppe = CurveSteps + 1;
        int ec = s.EdgeCount;
        var edgeA = new int[ec];
        var edgeB = new int[ec];
        var edgeSource = new byte[ec];
        var edgeCurve = new byte[ec];
        var pool = new List<Vector3>();
        int kept = 0;
        for (int e = 0; e < ec; e++)
        {
            int a = remap[s.EdgeA[e]], b = remap[s.EdgeB[e]];
            if (a < 0 || b < 0)
                continue;
            edgeA[kept] = a;
            edgeB[kept] = b;
            edgeSource[kept] = s.EdgeSource[e];
            int off = s.EdgeCurveOffset[e];
            if (off >= 0 && off + ppe <= s.CurvePoints.Length)
            {
                edgeCurve[kept] = 1;
                for (int p = 0; p < ppe; p++)
                    pool.Add(s.CurvePoints[off + p]);
            }
            kept++;
        }

        int rc = s.RegionCount;
        var regionXy = new int[rc * 2];
        for (int r = 0; r < rc; r++)
        {
            regionXy[r * 2] = s.RegionCoord[r].X;
            regionXy[r * 2 + 1] = s.RegionCoord[r].Y;
        }

        ushort[] passives = [];
        int[] accountKeys = [], accountValues = [];
        try
        {
            var list = GameController.IngameState.ServerData.AtlasPassiveSkillIds;
            if (list != null)
                passives = [.. list];
        }
        catch (Exception e)
        {
            LogDiskOnce($"ExileMapsLite account passives: {e.Message}");
            passives = [];
        }
        try
        {
            var stats = GameController.IngameState.ServerData.AtlasStats;
            if (stats != null)
            {
                var keys = new List<int>(stats.Count);
                var values = new List<int>(stats.Count);
                foreach (var kv in stats)
                {
                    keys.Add((int)kv.Key);
                    values.Add(kv.Value);
                }
                accountKeys = [.. keys];
                accountValues = [.. values];
            }
        }
        catch (Exception e)
        {
            LogDiskOnce($"ExileMapsLite account stats: {e.Message}");
            accountKeys = [];
            accountValues = [];
        }

        using var file = new MemoryStream();
        using (var w = new BinaryWriter(file, Encoding.UTF8, true))
        {
            w.Write("EMLC"u8);
            w.Write(FormatVersion);
            w.Write((ushort)0);
            w.Write(build ?? "");
            w.Write(league ?? "");
            w.Write((ulong)0);
            w.Write(k);
            w.Write(kept);
            w.Write(rc);
            w.Write(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        WriteSection(file, SectionStrings, w =>
        {
            w.Write(strings.Count);
            foreach (var str in strings)
                w.Write(str);
        });
        WriteSection(file, SectionNodes, w =>
        {
            Block(w, xy, k * 2);
            Block(w, pos, k);
            Block(w, mapRow, k);
            Block(w, region, k);
            Block(w, nameIdx, k);
            Block(w, mapIdx, k);
            Block(w, areaIdx, k);
            Block(w, biomeIdx, k);
            Block(w, state, k);
            Block(w, raw, k);
            Block(w, flagsOut, k);
            Block(w, seen, k);
        });
        WriteSection(file, SectionRegions, w =>
        {
            Block(w, regionXy, rc * 2);
            Block(w, s.RegionSeed, rc);
            Block(w, s.RegionTier, rc);
        });
        WriteSection(file, SectionEdges, w =>
        {
            Block(w, edgeA, kept);
            Block(w, edgeB, kept);
            Block(w, edgeSource, kept);
            Block(w, edgeCurve, kept);
        });
        WriteSection(file, SectionCurves, w =>
        {
            w.Write(ppe);
            w.Write(pool.Count / ppe);
            w.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(pool)));
        });
        WriteSection(file, SectionStats, w =>
        {
            Block(w, statOff, k + 1);
            Block(w, statIds, statIds.Length);
            Block(w, statValues, statValues.Length);
        });
        WriteSection(file, SectionContent, w =>
        {
            Block(w, contentOff, k + 1);
            Block(w, contentIds, contentIds.Length);
        });
        WriteSection(file, SectionAccount, w =>
        {
            w.Write(passives.Length);
            Block(w, passives, passives.Length);
            w.Write(accountKeys.Length);
            Block(w, accountKeys, accountKeys.Length);
            Block(w, accountValues, accountValues.Length);
        });
        return file.ToArray();
    }

    static void Block<T>(BinaryWriter w, T[] data, int count) where T : unmanaged =>
        w.Write(MemoryMarshal.AsBytes(data.AsSpan(0, count)));

    static void WriteSection(MemoryStream file, ushort tag, Action<BinaryWriter> fill)
    {
        using var body = new MemoryStream();
        using (var bw = new BinaryWriter(body, Encoding.UTF8, true))
            fill(bw);
        var payload = body.GetBuffer().AsSpan(0, (int)body.Length);
        using var w = new BinaryWriter(file, Encoding.UTF8, true);
        w.Write(tag);
        w.Write((uint)payload.Length);
        w.Write(payload);
        w.Write(Crc32(payload));
    }

    static readonly uint[] CrcTable = BuildCrcTable();

    static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    #endregion

    #region Load

    const int MaxCount = 1_000_000;
    const int NodeRowBytes = 48;
    const long MaxFileBytes = 64L * 1024 * 1024;

    sealed record LoadedAtlas(StaticAtlas Static, DynAtlas Dyn);

    sealed class DiskCheck
    {
        public readonly Dictionary<Vector2i, (uint Seed, byte Tier)> Seeds = [];
        public readonly Dictionary<Vector2i, (int Matched, int Differ)> Rows = [];
        public readonly HashSet<Vector2i> Mismatched = [];
        public readonly Dictionary<Vector2i, int> DiskCount = [];
        public readonly HashSet<int> Seen = [];
        public int Applied, PendingApplied = -1;
        public bool DropAll, AppliedAll, PendingAll;
    }

    volatile bool loading;
    volatile LoadedAtlas pendingLoad;
    volatile string loadAttempt;
    volatile bool saveBlocked;
    DiskCheck diskCheck;
    string loadedLeague, loadedBuild;
    long lastLoadCheckMs;

    void ResetLoadState()
    {
        pendingLoad = null;
        loadAttempt = null;
        diskCheck = null;
        saveBlocked = false;
        lastLoadCheckMs = 0;
    }

    void TickLoad()
    {
        var pending = pendingLoad;
        if (pending != null)
        {
            if (string.IsNullOrEmpty(League()))
                return;
            long gate = Environment.TickCount64;
            if (gate - lastWriteMs < MinWriteGapMs)
                return;
            lastWriteMs = gate;
            pendingLoad = null;
            refreshing = true;
            Task.Run(() =>
            {
                try
                {
                    MergeLoaded(pending.Static, pending.Dyn);
                }
                catch (Exception e)
                {
                    LogDiskOnce($"ExileMapsLite cache merge: {e.Message}");
                }
                finally
                {
                    refreshing = false;
                }
            });
            return;
        }
        if (loading || !Settings.Cache.LoadOnStart)
            return;
        long now = Environment.TickCount64;
        if (now - lastLoadCheckMs < 1000)
            return;
        lastLoadCheckMs = now;
        string live = League();
        if (string.IsNullOrEmpty(live) || live == loadAttempt)
            return;
        string bound = boundLeague;
        if (!string.IsNullOrEmpty(bound) && bound != live)
            return;
        loadAttempt = live;
        loading = true;
        Task.Run(RunLoad);
    }

    void RunLoad()
    {
        try
        {
            long t = Stopwatch.GetTimestamp();
            if (LoadCache(out var s, out var d))
                pendingLoad = new LoadedAtlas(s, d);
            AtlasPerf.Record("load", Stopwatch.GetTimestamp() - t);
        }
        catch (Exception e)
        {
            LogDiskOnce($"ExileMapsLite cache load: {e.Message}");
        }
        finally
        {
            loading = false;
        }
    }

    bool DropFile(string why)
    {
        LogDiskOnce($"ExileMapsLite saved cache ignored: {why}");
        return false;
    }

    bool LoadCache(out StaticAtlas s, out DynAtlas d)
    {
        s = null;
        d = null;
        try
        {
            string league = League();
            string path = CachePathFor(league);
            if (path == null || !File.Exists(path))
                return false;
            if (new FileInfo(path).Length > MaxFileBytes)
                return DropFile("file larger than 64 MB");
            byte[] data = File.ReadAllBytes(path);
            return ParseCache(data, path, league, out s, out d);
        }
        catch (Exception e)
        {
            s = null;
            d = null;
            return DropFile(e.Message);
        }
    }

    static T[] Take<T>(byte[] data, ref int o, int count) where T : unmanaged
    {
        var arr = new T[count];
        var bytes = MemoryMarshal.AsBytes(arr.AsSpan());
        data.AsSpan(o, bytes.Length).CopyTo(bytes);
        o += bytes.Length;
        return arr;
    }

    static bool TakeOffsets(byte[] data, (int Off, int Len) sec, int k, out int[] offsets, out int total, out int next)
    {
        offsets = null;
        total = 0;
        next = sec.Off;
        if (sec.Len < 4L * (k + 1))
            return false;
        offsets = Take<int>(data, ref next, k + 1);
        if (offsets[0] != 0)
            return false;
        for (int i = 0; i < k; i++)
            if (offsets[i + 1] < offsets[i])
                return false;
        total = offsets[k];
        return true;
    }

    bool ParseCache(byte[] data, string path, string league, out StaticAtlas s, out DynAtlas d)
    {
        s = null;
        d = null;
        if (data.Length < 8 || !data.AsSpan(0, 4).SequenceEqual("EMLC"u8))
            return DropFile("bad magic");

        ushort version;
        string build, fileLeague;
        int k, ec, rc, pos;
        try
        {
            using var ms = new MemoryStream(data, false);
            using var br = new BinaryReader(ms, Encoding.UTF8);
            br.ReadBytes(4);
            version = br.ReadUInt16();
            br.ReadUInt16();
            build = br.ReadString();
            fileLeague = br.ReadString();
            br.ReadUInt64();
            k = br.ReadInt32();
            ec = br.ReadInt32();
            rc = br.ReadInt32();
            br.ReadInt64();
            pos = (int)ms.Position;
        }
        catch (Exception e)
        {
            return DropFile($"header unreadable ({e.Message})");
        }

        if (version == 0)
            return DropFile("formatVersion 0");
        if (fileLeague != league)
            return DropFile($"league '{fileLeague}' differs from '{league}'");
        if (version > FormatVersion)
            saveBlocked = true;
        if (k < 0 || ec < 0 || rc < 0 || k > MaxCount || ec > MaxCount || rc > MaxCount)
            return DropFile("header counts out of range");
        if (k == 0)
            return DropFile("no nodes");
        bool tooNew = version > FormatVersion;
        if (tooNew)
        {
            try
            {
                string bak = $"{path}.v{version}.bak";
                if (!File.Exists(bak))
                    File.Copy(path, bak);
            }
            catch (Exception e)
            {
                LogDiskOnce($"ExileMapsLite cache backup: {e.Message}");
            }
        }

        var sections = new Dictionary<ushort, (int Off, int Len)>();
        while (pos + 6 <= data.Length)
        {
            ushort tag = BitConverter.ToUInt16(data, pos);
            uint len = BitConverter.ToUInt32(data, pos + 2);
            long end = (long)pos + 6 + len + 4;
            if (end > data.Length)
            {
                LogDiskOnce($"ExileMapsLite saved cache truncated in section {tag}");
                break;
            }
            int off = pos + 6;
            if (Crc32(data.AsSpan(off, (int)len)) != BitConverter.ToUInt32(data, off + (int)len))
                LogDiskOnce($"ExileMapsLite saved cache section {tag} failed its checksum");
            else
                sections.TryAdd(tag, (off, (int)len));
            pos = (int)end;
        }

        if (!sections.TryGetValue(SectionStrings, out var strSec) || !sections.TryGetValue(SectionNodes, out var nodeSec))
            return DropFile("Nodes or Strings section is missing or corrupt");

        string[] strings;
        try
        {
            using var sr = new BinaryReader(new MemoryStream(data, strSec.Off, strSec.Len, false), Encoding.UTF8);
            int n = sr.ReadInt32();
            if (n < 0 || n > MaxCount || n > strSec.Len)
                return DropFile("string table size out of range");
            strings = new string[n];
            for (int i = 0; i < n; i++)
                strings[i] = string.Intern(sr.ReadString());
        }
        catch (Exception e)
        {
            return DropFile($"string table unreadable ({e.Message})");
        }

        if (nodeSec.Len != (long)NodeRowBytes * k)
            return DropFile("Nodes section size does not match the header");

        int o = nodeSec.Off;
        var xy = Take<int>(data, ref o, k * 2);
        var posArr = Take<Vector3>(data, ref o, k);
        var mapRow = Take<byte>(data, ref o, k);
        var region = Take<int>(data, ref o, k);
        var nameIdx = Take<int>(data, ref o, k);
        var mapIdx = Take<int>(data, ref o, k);
        var areaIdx = Take<int>(data, ref o, k);
        var biomeIdx = Take<int>(data, ref o, k);
        var state = Take<byte>(data, ref o, k);
        var raw = Take<byte>(data, ref o, k);
        var fileFlags = Take<byte>(data, ref o, k);
        var seen = Take<int>(data, ref o, k);

        var coord = new Vector2i[k];
        var name = new string[k];
        var mapId = new string[k];
        var areaId = new string[k];
        var biomeId = new string[k];
        var flags = new byte[k];
        var dynFlags = new byte[k];
        var index = new Dictionary<Vector2i, int>(k);
        int sn = strings.Length;
        for (int i = 0; i < k; i++)
        {
            coord[i] = new Vector2i(xy[i * 2], xy[i * 2 + 1]);
            if (!index.TryAdd(coord[i], i))
                return DropFile("duplicate node coordinate");
            if (nameIdx[i] < -1 || nameIdx[i] >= sn || mapIdx[i] < -1 || mapIdx[i] >= sn || areaIdx[i] < -1 || areaIdx[i] >= sn || biomeIdx[i] < -1 || biomeIdx[i] >= sn)
                return DropFile("string index out of range");
            name[i] = nameIdx[i] < 0 ? null : strings[nameIdx[i]];
            mapId[i] = mapIdx[i] < 0 ? null : strings[mapIdx[i]];
            areaId[i] = areaIdx[i] < 0 ? null : strings[areaIdx[i]];
            biomeId[i] = biomeIdx[i] < 0 ? null : strings[biomeIdx[i]];
            flags[i] = (byte)(fileFlags[i] & PersistedFlagMask);
            dynFlags[i] = (byte)((flags[i] & (NodeFlag.HasPos | NodeFlag.Ghost)) | NodeFlag.FromDisk);
        }

        Vector2i[] regionCoord = [];
        uint[] regionSeed = [];
        byte[] regionTier = [];
        bool regionsOk = false;
        if (sections.TryGetValue(SectionRegions, out var rs) && rs.Len == 13L * rc)
        {
            int ro = rs.Off;
            var rxy = Take<int>(data, ref ro, rc * 2);
            regionSeed = Take<uint>(data, ref ro, rc);
            regionTier = Take<byte>(data, ref ro, rc);
            regionCoord = new Vector2i[rc];
            for (int r = 0; r < rc; r++)
                regionCoord[r] = new Vector2i(rxy[r * 2], rxy[r * 2 + 1]);
            regionsOk = true;
            for (int i = 0; i < k && regionsOk; i++)
                regionsOk = (uint)region[i] < (uint)rc && regionCoord[region[i]] == StaticBuilder.RegionOf(coord[i]);
        }
        if (!regionsOk)
        {
            if (sections.ContainsKey(SectionRegions))
                LogDiskOnce("ExileMapsLite saved cache regions unusable, rebuilt from coordinates");
            var regionMap = new Dictionary<Vector2i, int>();
            var list = new List<Vector2i>();
            for (int i = 0; i < k; i++)
            {
                var rg = StaticBuilder.RegionOf(coord[i]);
                if (!regionMap.TryGetValue(rg, out int r))
                {
                    r = list.Count;
                    regionMap[rg] = r;
                    list.Add(rg);
                }
                region[i] = r;
            }
            regionCoord = [.. list];
            rc = regionCoord.Length;
            regionSeed = new uint[rc];
            regionTier = new byte[rc];
        }

        int[] edgeA = [], edgeB = [], edgeCurve = [];
        byte[] edgeSource = [];
        Vector3[] curvePoints = [];
        int edgeCount = 0;
        if (sections.TryGetValue(SectionEdges, out var es))
        {
            if (es.Len != 10L * ec)
                LogDiskOnce("ExileMapsLite saved cache edges size mismatch, edges dropped");
            else
            {
                int eo = es.Off;
                var ea = Take<int>(data, ref eo, ec);
                var eb = Take<int>(data, ref eo, ec);
                var esrc = Take<byte>(data, ref eo, ec);
                var ecv = Take<byte>(data, ref eo, ec);
                bool ok = true;
                int present = 0;
                for (int e = 0; e < ec && ok; e++)
                {
                    ok = (uint)ea[e] < (uint)k && (uint)eb[e] < (uint)k && ea[e] != eb[e];
                    if (ecv[e] == 1)
                        present++;
                }
                if (!ok)
                    LogDiskOnce("ExileMapsLite saved cache edge ids out of range, edges dropped");
                else
                {
                    edgeA = ea;
                    edgeB = eb;
                    edgeSource = esrc;
                    edgeCount = ec;
                    edgeCurve = new int[ec];
                    Array.Fill(edgeCurve, -1);
                    int ppe = CurveSteps + 1;
                    if (sections.TryGetValue(SectionCurves, out var cs))
                    {
                        int co = cs.Off;
                        if (cs.Len >= 8 && BitConverter.ToInt32(data, co) == ppe && BitConverter.ToInt32(data, co + 4) == present && cs.Len == 8L + (long)present * ppe * 12)
                        {
                            co += 8;
                            curvePoints = Take<Vector3>(data, ref co, present * ppe);
                            int run = 0;
                            for (int e = 0; e < ec; e++)
                                if (ecv[e] == 1)
                                    edgeCurve[e] = run++ * ppe;
                        }
                        else
                            LogDiskOnce("ExileMapsLite saved cache curves unusable, curves dropped");
                    }
                }
            }
        }

        var statOff = new int[k + 1];
        int[] statId = [], statValue = [];
        if (sections.TryGetValue(SectionStats, out var ss))
        {
            if (TakeOffsets(data, ss, k, out var so, out int st, out int sNext) && ss.Len == 4L * (k + 1) + 8L * st)
            {
                statOff = so;
                statId = Take<int>(data, ref sNext, st);
                statValue = Take<int>(data, ref sNext, st);
            }
            else
                LogDiskOnce("ExileMapsLite saved cache stats unusable, stats dropped");
        }

        var contentOff = new int[k + 1];
        byte[] contentId = [];
        if (sections.TryGetValue(SectionContent, out var cts))
        {
            if (TakeOffsets(data, cts, k, out var co2, out int ct, out int cNext) && cts.Len == 4L * (k + 1) + ct)
            {
                contentOff = co2;
                contentId = Take<byte>(data, ref cNext, ct);
            }
            else
                LogDiskOnce("ExileMapsLite saved cache content unusable, content dropped");
        }

        s = new StaticAtlas
        {
            Count = k,
            EdgeCount = edgeCount,
            RegionCount = rc,
            CurvePointCount = curvePoints.Length,
            Coord = coord,
            Pos = posArr,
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
            EdgeCurveOffset = edgeCurve,
            EdgeSource = edgeSource,
            CurvePoints = curvePoints,
        };
        d = new DynAtlas
        {
            Count = k,
            State = state,
            RawFlags = raw,
            Flags = dynFlags,
            LastSeen = seen,
            ContentOffset = contentOff,
            ContentId = contentId,
            StatOffset = statOff,
            StatId = statId,
            StatValue = statValue,
        };
        loadedLeague = fileLeague;
        loadedBuild = build;
        return true;
    }

    #endregion

    #region Merge

    static bool IsLiveNode(StaticAtlas st, int id) => (st.Flags[id] & NodeFlag.Ghost) == 0 && st.Name[id] != null;

    static bool ShouldDropAll(DiskCheck check)
    {
        if (check.Mismatched.Count >= 2)
            return true;
        foreach (var row in check.Rows)
            if (row.Value.Matched > 0 && row.Value.Matched >= Math.Min(5, check.DiskCount.GetValueOrDefault(row.Key)) && row.Value.Differ * 2 > row.Value.Matched)
                return true;
        return false;
    }

    void MergeLoaded(StaticAtlas ls, DynAtlas ld)
    {
        string live = League();
        string bound = boundLeague;
        if (string.IsNullOrEmpty(live) || live != loadedLeague || (!string.IsNullOrEmpty(bound) && bound != live))
            return;

        var cur = cache.Static;
        var front = cache.Dyn;
        bool cold = cur.Count == 0;
        var builder = new StaticBuilder(cur);
        var check = new DiskCheck();

        for (int r = 0; r < ls.RegionCount; r++)
        {
            var rc = ls.RegionCoord[r];
            uint seed = ls.RegionSeed[r];
            byte tier = ls.RegionTier[r];
            if (seed == 0 && tier == 0)
                continue;
            if (seededRegions.Contains(rc) && builder.RegionInfo(rc, out uint liveSeed, out byte liveTier))
            {
                if (liveSeed != seed || liveTier != tier)
                    check.Mismatched.Add(rc);
            }
            else
                check.Seeds[rc] = (seed, tier);
        }

        for (int i = 0; i < ls.Count; i++)
        {
            if ((ls.Flags[i] & NodeFlag.Ghost) == 0)
            {
                var drc = StaticBuilder.RegionOf(ls.Coord[i]);
                check.DiskCount[drc] = check.DiskCount.GetValueOrDefault(drc) + 1;
            }
            if ((ls.Flags[i] & NodeFlag.Ghost) != 0 || !cur.Index.TryGetValue(ls.Coord[i], out int id) || !IsLiveNode(cur, id))
                continue;
            var rc = StaticBuilder.RegionOf(ls.Coord[i]);
            check.Rows.TryGetValue(rc, out var tally);
            check.Rows[rc] = (tally.Matched + 1, tally.Differ + (ls.MapRow[i] != cur.MapRow[id] ? 1 : 0));
        }
        check.Applied = check.Mismatched.Count;

        if (ShouldDropAll(check))
        {
            LogMessage("ExileMapsLite: saved atlas no longer matches the game, ignoring the saved file and rewriting it on the next save");
            Volatile.Write(ref lastSavedVersion, -1);
            return;
        }

        var map = new int[ls.Count];
        var fromDisk = new List<(int Id, int Disk)>();
        var newPos = new Dictionary<Vector3, Vector2i>();
        var newCurved = new HashSet<(Vector2i, Vector2i)>();
        for (int i = 0; i < ls.Count; i++)
        {
            map[i] = -1;
            var c = ls.Coord[i];
            if (check.Mismatched.Contains(StaticBuilder.RegionOf(c)))
                continue;
            bool ghost = (ls.Flags[i] & NodeFlag.Ghost) != 0;
            if (cur.Index.TryGetValue(c, out int id))
            {
                if (ghost || IsLiveNode(cur, id))
                {
                    map[i] = id;
                    continue;
                }
                builder.UpgradeNode(id, ls.Pos[i], ls.Name[i], ls.MapId[i], ls.AreaId[i], ls.BiomeId[i], ls.MapRow[i], false);
            }
            else
                id = builder.AddNode(c, ls.Pos[i], ls.Name[i], ls.MapId[i], ls.AreaId[i], ls.BiomeId[i], ls.MapRow[i], ghost);
            map[i] = id;
            if ((ls.Flags[i] & NodeFlag.PosApprox) != 0)
                builder.OrFlags(id, NodeFlag.PosApprox);
            fromDisk.Add((id, i));
            if (!ghost && ls.Pos[i] != Vector3.Zero)
                newPos[Round(ls.Pos[i])] = c;
        }

        for (int r = 0; r < ls.RegionCount; r++)
        {
            var rc = ls.RegionCoord[r];
            if (check.Mismatched.Contains(rc) || seededRegions.Contains(rc) || (ls.RegionSeed[r] == 0 && ls.RegionTier[r] == 0))
                continue;
            builder.RegionId(rc, ls.RegionSeed[r], ls.RegionTier[r]);
        }

        int ppe = CurveSteps + 1;
        for (int e = 0; e < ls.EdgeCount; e++)
        {
            int a = map[ls.EdgeA[e]], b = map[ls.EdgeB[e]];
            if (a < 0 || b < 0)
                continue;
            int ne = builder.AddEdge(a, b, ls.EdgeSource[e]);
            int off = ls.EdgeCurveOffset[e];
            if (off < 0 || off + ppe > ls.CurvePoints.Length)
                continue;
            var ca = ls.Coord[ls.EdgeA[e]];
            var cb = ls.Coord[ls.EdgeB[e]];
            if (!builder.HasCurve(ne))
            {
                var pts = new Vector3[ppe];
                Array.Copy(ls.CurvePoints, off, pts, 0, ppe);
                var key = EdgeKey(ca, cb);
                if (key.Item1 != ca)
                    Array.Reverse(pts);
                builder.SetCurve(ne, pts);
            }
            newCurved.Add(EdgeKey(ca, cb));
        }

        cache.BuildChanged = loadedBuild != GameBuild();
        if (string.IsNullOrEmpty(boundLeague))
            boundLeague = live;
        if (builder.Changed)
            cache.PublishStatic(builder.Build());
        foreach (var kv in newPos)
            posIndex.TryAdd(kv.Key, kv.Value);
        curvedEdges.UnionWith(newCurved);
        diskCheck = check;

        if (fromDisk.Count > 0)
            PublishLoadedDyn(cache.Static, front, ld, fromDisk);

        if (cold)
            Volatile.Write(ref lastSavedVersion, cache.Version);
        LogMessage($"ExileMapsLite: loaded {fromDisk.Count} of {ls.Count} saved nodes from the cache file");
    }

    void PublishLoadedDyn(StaticAtlas ns, DynAtlas front, DynAtlas ld, List<(int Id, int Disk)> fromDisk)
    {
        int total = ns.Count;
        var diskOf = new int[total];
        Array.Fill(diskOf, -1);
        foreach (var (id, di) in fromDisk)
            diskOf[id] = di;

        var back = cache.NextWriteBuffer();
        EnsureNodeCapacity(back, total);
        int cc = 0, sc = 0;
        back.ContentOffset[0] = 0;
        back.StatOffset[0] = 0;
        for (int id = 0; id < total; id++)
        {
            byte sf = (byte)(ns.Flags[id] & StaticFlagMask);
            int di = diskOf[id];
            if (di >= 0)
            {
                back.State[id] = ld.State[di];
                back.RawFlags[id] = ld.RawFlags[di];
                back.LastSeen[id] = ld.LastSeen[di];
                back.ModFp[id] = 0;
                back.Flags[id] = (byte)(sf | NodeFlag.FromDisk);
                AppendRange(back, ld, di, ref cc, ref sc);
            }
            else if (id < front.Count)
            {
                back.State[id] = front.State[id];
                back.RawFlags[id] = front.RawFlags[id];
                back.LastSeen[id] = front.LastSeen[id];
                back.ModFp[id] = front.ModFp[id];
                back.Flags[id] = (byte)((front.Flags[id] & ~StaticFlagMask) | sf);
                AppendRange(back, front, id, ref cc, ref sc);
            }
            else
            {
                back.State[id] = 0;
                back.RawFlags[id] = 0;
                back.LastSeen[id] = 0;
                back.ModFp[id] = 0;
                back.Flags[id] = sf;
            }
            back.ContentOffset[id + 1] = cc;
            back.StatOffset[id + 1] = sc;
        }
        ClearDynTail(back, total, cc, sc);
        back.Count = total;
        cache.PublishDyn(back);
        if (ReferenceEquals(front, DynAtlas.Empty))
            foreach (var free in cache.FreeBuffers())
                CopyDyn(back, free, total, cc, sc);
    }

    static void AppendRange(DynAtlas dst, DynAtlas src, int i, ref int cc, ref int sc)
    {
        int c0 = src.ContentOffset[i], c1 = src.ContentOffset[i + 1];
        if (c1 > c0)
        {
            EnsureContentCapacity(dst, cc + c1 - c0);
            Array.Copy(src.ContentId, c0, dst.ContentId, cc, c1 - c0);
            cc += c1 - c0;
        }
        int s0 = src.StatOffset[i], s1 = src.StatOffset[i + 1];
        if (s1 > s0)
        {
            EnsureStatCapacity(dst, sc + s1 - s0);
            Array.Copy(src.StatId, s0, dst.StatId, sc, s1 - s0);
            Array.Copy(src.StatValue, s0, dst.StatValue, sc, s1 - s0);
            sc += s1 - s0;
        }
    }

    static void ClearDynTail(DynAtlas d, int count, int cc, int sc)
    {
        Array.Clear(d.State, count, d.State.Length - count);
        Array.Clear(d.RawFlags, count, d.RawFlags.Length - count);
        Array.Clear(d.Flags, count, d.Flags.Length - count);
        Array.Clear(d.LastSeen, count, d.LastSeen.Length - count);
        Array.Clear(d.ModFp, count, d.ModFp.Length - count);
        Array.Clear(d.ContentOffset, count + 1, d.ContentOffset.Length - count - 1);
        Array.Clear(d.StatOffset, count + 1, d.StatOffset.Length - count - 1);
        Array.Clear(d.ContentId, cc, d.ContentId.Length - cc);
        Array.Clear(d.StatId, sc, d.StatId.Length - sc);
        Array.Clear(d.StatValue, sc, d.StatValue.Length - sc);
    }

    static void CopyDyn(DynAtlas src, DynAtlas dst, int count, int cc, int sc)
    {
        EnsureNodeCapacity(dst, count);
        EnsureContentCapacity(dst, cc);
        EnsureStatCapacity(dst, sc);
        Array.Copy(src.State, dst.State, count);
        Array.Copy(src.RawFlags, dst.RawFlags, count);
        Array.Copy(src.Flags, dst.Flags, count);
        Array.Copy(src.LastSeen, dst.LastSeen, count);
        Array.Copy(src.ModFp, dst.ModFp, count);
        Array.Copy(src.ContentOffset, dst.ContentOffset, count + 1);
        Array.Copy(src.StatOffset, dst.StatOffset, count + 1);
        Array.Copy(src.ContentId, dst.ContentId, cc);
        Array.Copy(src.StatId, dst.StatId, sc);
        Array.Copy(src.StatValue, dst.StatValue, sc);
        dst.Count = count;
        ClearDynTail(dst, count, cc, sc);
    }

    #endregion

    #region Stale

    void ApplyStale(StaticBuilder builder, StaticAtlas current, DynAtlas dyn, DiskCheck check, HashSet<int> dropped)
    {
        if (!check.DropAll && ShouldDropAll(check))
        {
            check.DropAll = true;
            LogMessage("ExileMapsLite: saved atlas no longer matches the game, dropping every disk-only node");
        }
        bool all = check.DropAll;
        if (all ? check.AppliedAll : check.Applied == check.Mismatched.Count)
            return;

        int count = 0;
        int limit = Math.Min(current.Count, dyn.Count);
        for (int id = 0; id < limit; id++)
        {
            if ((dyn.Flags[id] & NodeFlag.FromDisk) == 0 || check.Seen.Contains(id))
                continue;
            if (!all && !check.Mismatched.Contains(current.RegionCoord[current.Region[id]]))
                continue;
            if (builder.Tombstone(id))
            {
                dropped.Add(id);
                var key = Round(current.Pos[id]);
                if (posIndex.TryGetValue(key, out var pc) && pc == current.Coord[id])
                    posIndex.Remove(key);
                count++;
            }
        }
        if (count > 0)
        {
            for (int e = 0; e < current.EdgeCount; e++)
                if (dropped.Contains(current.EdgeA[e]) || dropped.Contains(current.EdgeB[e]))
                {
                    var key = EdgeKey(current.Coord[current.EdgeA[e]], current.Coord[current.EdgeB[e]]);
                    curvedEdges.Remove(key);
                    curveSig.Remove(key);
                }
            LogMessage($"ExileMapsLite: dropped {count} saved nodes that the live atlas contradicts");
        }
        check.PendingApplied = check.Mismatched.Count;
        check.PendingAll = all;
        if (all)
            Volatile.Write(ref lastSavedVersion, -1);
    }

    #endregion
}
