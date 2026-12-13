using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.PoEMemory.FilesInMemory;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using GameOffsets2.Native;

namespace ExileMapsLite;

[StructLayout(LayoutKind.Explicit)]
internal struct WorldMapEndgamePage
{
    [FieldOffset(0x310)] public long ConnectionsOwner;
}

[StructLayout(LayoutKind.Explicit)]
internal struct WorldMapConnections
{
    public const int OffsetInOwner = 0x1548;

    [FieldOffset(0x3E8)] public long Records;
    [FieldOffset(0x3F0)] public long Capacity;
    [FieldOffset(0x3F8)] public long Count;
}

[StructLayout(LayoutKind.Explicit, Size = 184)]
internal struct ConnectionRecord
{
    [FieldOffset(0)] public long BackPtr;
    [FieldOffset(56)] public Vector4 P0;
    [FieldOffset(72)] public Vector4 P1;
    [FieldOffset(88)] public Vector4 P2;
    [FieldOffset(104)] public Vector4 P3;
    [FieldOffset(172)] public int GameSegments;
}

#region Atlas reader

internal struct AtlasNodeRow
{
    public Vector2i Coordinate;
    public long Element;
    public Vector3 Position;
}

internal struct AtlasAdjRow
{
    public Vector2i Source;
    public Vector2i[] Targets;
}

internal sealed class NodeData
{
    public bool Detail;
    public bool Identity;
    public bool FingerprintFailed;
    public Vector2i Coordinate;
    public uint Seed;
    public byte Tier;
    public byte MapRow;
    public byte RawState;
    public byte FissureFamily;
    public byte FissureDepth;
    public bool Cleansed;
    public string AreaName, AreaId, MapId, BiomeId;
    public WorldArea Area;
    public long AreaAddress;
    public string DetailError;
    public readonly List<(int Id, int Value)> Stats = [];
    public readonly List<(int Id, int Value)> ContentStats = [];
    public readonly List<ModsDat.ModRecord> AbyssMods = [];
    public readonly List<string> ContentIds = [];

    public bool Unlocked => (RawState & 1) != 0;
    public bool Visited => (RawState & 2) != 0;
    public bool Completed => Visited && Unlocked;

    public void Reset()
    {
        Coordinate = default;
        Seed = 0;
        Tier = 0;
        MapRow = 0;
        RawState = 0;
        FissureFamily = 0;
        FissureDepth = 0;
        Cleansed = false;
        AreaName = AreaId = MapId = BiomeId = null;
        Area = null;
        AreaAddress = 0;
        DetailError = null;
        FingerprintFailed = false;
        Stats.Clear();
        ContentStats.Clear();
        AbyssMods.Clear();
        ContentIds.Clear();
    }
}

internal interface IAtlasReader
{
    int NodeCount(AtlasPanel atlas);
    int AdjacencyCount(AtlasPanel atlas);
    bool ReadNodes(AtlasPanel atlas, List<AtlasNodeRow> into, bool withPosition = false, Func<Vector2i, bool> wantElement = null);
    bool ReadAdjacency(AtlasPanel atlas, List<AtlasAdjRow> into);
    bool ReadNode(AtlasPanel atlas, in AtlasNodeRow row, NodeData into);
    int AtlasId(AtlasPanel atlas);
}

internal static class AtlasReaders
{
    public static readonly IAtlasReader Current = new FrameworkAtlasReader();
    public static string LastError;
}

internal sealed class FrameworkAtlasReader : IAtlasReader
{
    public int NodeCount(AtlasPanel atlas) => atlas.Descriptions.Count;

    public int AdjacencyCount(AtlasPanel atlas) => atlas.Points.Count;

    public int AtlasId(AtlasPanel atlas) => 0;

    public bool ReadNodes(AtlasPanel atlas, List<AtlasNodeRow> into, bool withPosition = false, Func<Vector2i, bool> wantElement = null)
    {
        into.Clear();
        bool complete = true;
        foreach (var d in atlas.Descriptions)
        {
            try
            {
                var row = new AtlasNodeRow { Coordinate = d.Coordinate };
                if (wantElement == null || wantElement(row.Coordinate))
                {
                    row.Element = d.Element?.Address ?? 0;
                    if (withPosition)
                        row.Position = d.Description3D?.Position ?? Vector3.Zero;
                }
                into.Add(row);
            }
            catch (Exception ex)
            {
                complete = false;
                AtlasReaders.LastError = ex.Message;
            }
        }
        return complete;
    }

    readonly List<Vector2i[]> targetPool = [];

    public bool ReadAdjacency(AtlasPanel atlas, List<AtlasAdjRow> into)
    {
        into.Clear();
        int r = 0;
        foreach (var set in atlas.Points)
        {
            int need = Math.Max(5, set.Targets.Count);
            Vector2i[] targets;
            if (r < targetPool.Count && targetPool[r].Length == need)
            {
                targets = targetPool[r];
                Array.Clear(targets);
            }
            else
            {
                targets = new Vector2i[need];
                if (r < targetPool.Count)
                    targetPool[r] = targets;
                else
                    targetPool.Add(targets);
            }
            for (int i = 0; i < set.Targets.Count; i++)
                targets[i] = set.Targets[i];
            into.Add(new AtlasAdjRow { Source = set.Source, Targets = targets });
            r++;
        }
        return true;
    }

    public bool ReadNode(AtlasPanel atlas, in AtlasNodeRow row, NodeData into)
    {
        into.Reset();
        if (row.Element == 0)
            return false;
        var el = atlas.GetObject<AtlasPanelNode>(row.Element);

        into.Coordinate = row.Coordinate;
        try
        {
            into.Area = el.Area;
            into.AreaAddress = into.Area?.Address ?? 0;
            into.MapRow = el.ModRollSalt;
            into.Seed = (uint)el.ModRollSeed;
            into.Tier = el.ModRollTier;
            into.FissureFamily = el.AbyssFissureFamily;
            into.FissureDepth = el.AbyssFissureDepth;
            into.Cleansed = el.IsCleansed;
        }
        catch
        {
            into.FingerprintFailed = true;
            if (into.Identity)
                throw;
        }

        if (into.Identity || into.Detail)
        {
            var area = into.Area;
            into.AreaName = area?.Name;
            into.AreaId = area?.Id;
            into.MapId = el.Map?.Area?.Id;
            into.BiomeId = el.Biome?.Id;
        }

        var flagList = el.Flags;
        byte raw = 0;
        if (flagList != null)
            for (int b = 0; b < flagList.Count && b < 8; b++)
                if (flagList[b])
                    raw |= (byte)(1 << b);
        into.RawState = raw;

        if (!into.Detail)
            return true;

        var content = el.Content;
        if (content != null)
            for (int k = 0; k < content.Count; k++)
            {
                string id = content[k]?.Id;
                if (!string.IsNullOrEmpty(id))
                    into.ContentIds.Add(id);
            }

        try
        {
            var stats = el.Stats;
            if (stats != null)
                foreach (var kv in stats)
                    into.Stats.Add(((int)kv.Key, kv.Value));

            var abyssMods = el.AbyssMods;
            if (abyssMods != null)
                into.AbyssMods.AddRange(abyssMods);

            if (content != null)
                for (int c = 0; c < content.Count; c++)
                {
                    var contentStats = content[c]?.Stats;
                    var values = content[c]?.StatValues;
                    if (contentStats == null || values == null)
                        continue;

                    int n = Math.Min(contentStats.Count, values.Count);
                    for (int i = 0; i < n; i++)
                    {
                        var record = contentStats[i];
                        int value = values[i];
                        if (record == null || value == 0 || string.IsNullOrEmpty(record.Key))
                            continue;

                        into.ContentStats.Add(((int)record.MatchingStat, value));
                    }
                }
        }
        catch (Exception ex)
        {
            into.DetailError = ex.Message;
        }
        return true;
    }
}

#endregion

#region Memory writes

internal enum PatchId
{
    KillAtlasFog,
    ForceAtlasFog,
    UnlockAtlasZoomOut,
    UnlockAtlasZoomIn,
    BlockCrashLog,
}

internal enum PatchState
{
    Off,
    Patched,
    Failed,
}

internal enum PatchKind
{
    Nop,
    RetargetFloat,
    RetAtEntry,
    Replace,
}

internal sealed class PatchSite
{
    public PatchId Id { get; init; }
    public PatchKind Kind { get; init; }

    public string Signature { get; init; }
    public string Anchor { get; init; }

    public int SigOffset { get; init; }
    public int Length { get; init; }

    public int Slot { get; init; } = -1;
    public byte[] Guard { get; init; }
    public byte[] From { get; init; }
    public byte[] To { get; init; }

    public float Expect { get; init; }
    public int MaskFrom { get; init; }
    public int MaskLen { get; init; }

    public string Note { get; init; }

    public IntPtr Address;
    public byte[] Original;
    public byte[] Patched;
    public float Stock;
    public bool Usable;
    public bool IsPatched;
    public bool Preexisting;

    public bool AppliedByUs;
}

internal sealed class Patcher : IDisposable
{
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint PageExecuteReadWrite = 0x40;

    public static readonly PatchSite[] Table =
    {
        new()
        {
            Id = PatchId.KillAtlasFog,
            Kind = PatchKind.Nop,
            Signature = "83 B8 ?? ?? ?? ?? 23 75 08 48 8B CB E8 ?? ?? ?? ??",
            SigOffset = 12,
            Length = 5,
            Note = "call that builds the fog material",
        },

        new()
        {
            Id = PatchId.ForceAtlasFog,
            Kind = PatchKind.Replace,
            Signature = "C7 45 94 FF FF 7F FF 49 8B 5E 50 E8 ?? ?? ?? ?? 48 8B 48 08 48 8B 83 ?? ?? ?? ??",
            SigOffset = 23,
            Length = 4,
            From = new byte[] { 0x90, 0x19, 0x00, 0x00 },
            To = new byte[] { 0x98, 0x19, 0x00, 0x00 },
            Note = "reveal circle shape repointed to the hide square",
        },

        new()
        {
            Id = PatchId.UnlockAtlasZoomOut,
            Kind = PatchKind.RetargetFloat,
            Signature = "F3 0F 10 05 ?? ?? ?? ?? EB 05 E8 ?? ?? ?? ?? F3 0F 59 C2 4C 8D 4C 24 ?? 48 8D 44 24 ?? 0F 2F C8",
            SigOffset = 0,
            Length = 8,
            Slot = 0,
            Expect = 0.85f,
            Note = "wheel floor",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomOut,
            Kind = PatchKind.RetargetFloat,
            Signature = "F3 0F 10 05 ?? ?? ?? ?? EB 09 E8 ?? ?? ?? ?? 49 8B 49 08 41 0F 2F 02",
            SigOffset = 0,
            Length = 8,
            Slot = 1,
            Expect = 0.85f,
            Note = "step floor",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomOut,
            Kind = PatchKind.Nop,
            Signature = "F3 0F 5F F0 F3 0F 5D F1 48 8B AF ?? ?? ?? ?? 45 33 C9",
            SigOffset = 0,
            Length = 4,
            MaskFrom = 0,
            MaskLen = 8,
            Note = "cursor zoom max re-clamp",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomOut,
            Kind = PatchKind.Nop,
            Signature = "F3 0F 5F F0 F3 0F 5D F1 0F 28 DE F3 0F 10 BD",
            SigOffset = 0,
            Length = 4,
            MaskFrom = 0,
            MaskLen = 8,
            Note = "travel zoom max re-clamp",
        },

        new()
        {
            Id = PatchId.UnlockAtlasZoomIn,
            Kind = PatchKind.RetargetFloat,
            Signature = "41 80 BA ?? ?? 00 00 0A 75 0A F3 0F 10 05 ?? ?? ?? ?? EB 08",
            SigOffset = 10,
            Length = 8,
            Slot = 2,
            Expect = 1.25f,
            Note = "wheel ceiling",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomIn,
            Kind = PatchKind.RetargetFloat,
            Signature = "80 B9 ?? ?? 00 00 0A 75 0A F3 0F 10 0D ?? ?? ?? ?? EB 08 E8",
            SigOffset = 9,
            Length = 8,
            Slot = 3,
            Expect = 1.25f,
            Note = "step ceiling",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomIn,
            Kind = PatchKind.Nop,
            Signature = "F3 0F 5F F0 F3 0F 5D F1 48 8B AF ?? ?? ?? ?? 45 33 C9",
            SigOffset = 4,
            Length = 4,
            MaskFrom = 0,
            MaskLen = 8,
            Note = "cursor zoom min re-clamp",
        },
        new()
        {
            Id = PatchId.UnlockAtlasZoomIn,
            Kind = PatchKind.Nop,
            Signature = "F3 0F 5F F0 F3 0F 5D F1 0F 28 DE F3 0F 10 BD",
            SigOffset = 4,
            Length = 4,
            MaskFrom = 0,
            MaskLen = 8,
            Note = "travel zoom min re-clamp",
        },

        new()
        {
            Id = PatchId.BlockCrashLog,
            Kind = PatchKind.RetAtEntry,
            Anchor = "PoE-%ld-%ld.dmp",
            Length = 15,
            Guard = new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x18, 0x44, 0x88, 0x4C, 0x24, 0x20, 0x48, 0x89, 0x54, 0x24, 0x10 },
            Note = "crash reporter, found from the dump filename literal. blocks the dump text, session log copy, packet capture, minidump, Config.ini upload and the reporter process",
        },
    };

    public const float MaxZoomOutFactor = 3.4f;
    public const float MaxZoomInFactor = 10f;

    private const int ScratchSlots = 4;
    private const uint MemCommitReserve = 0x3000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    private readonly Dictionary<PatchId, bool> _lastAttempt = new();
    private IntPtr _handle = IntPtr.Zero;
    private IntPtr _scratch = IntPtr.Zero;

    private bool EnsureScratch(long moduleBase)
    {
        if (_scratch != IntPtr.Zero) return true;

        for (long delta = 0x10000; delta < 0x40000000L; delta += 0x10000)
        {
            var up = VirtualAllocEx(_handle, new IntPtr(moduleBase + delta), new UIntPtr(4096), MemCommitReserve, PageReadWrite);
            if (up != IntPtr.Zero) { _scratch = up; return true; }

            var down = VirtualAllocEx(_handle, new IntPtr(moduleBase - delta), new UIntPtr(4096), MemCommitReserve, PageReadWrite);
            if (down != IntPtr.Zero) { _scratch = down; return true; }
        }

        LastError = "could not reserve a scratch page within rip relative reach of the client image";
        return false;
    }

    private long SlotAddress(PatchSite site) => _scratch.ToInt64() + site.Slot * 4;

    private static bool IsSlotSite(PatchSite site) =>
        site.Kind == PatchKind.RetargetFloat && site.Usable && site.Slot >= 0;

    public bool SetZoomLimits(float zoomOutFactor, float zoomInFactor)
    {
        if (!Attached || _scratch == IntPtr.Zero) return false;

        var outF = Math.Clamp(zoomOutFactor, 1f, MaxZoomOutFactor);
        var inF = Math.Clamp(zoomInFactor, 1f, MaxZoomInFactor);

        var ok = true;
        foreach (var site in Table)
        {
            if (!IsSlotSite(site)) continue;
            var want = site.Id == PatchId.UnlockAtlasZoomIn ? site.Stock * inF : site.Stock / outF;
            ok &= WriteFloats(SlotAddress(site), want);
        }

        return ok;
    }

    private void SeedScratch()
    {
        foreach (var site in Table)
            if (IsSlotSite(site)) WriteFloats(SlotAddress(site), site.Stock);
    }

    public bool Attached { get; private set; }
    public string LastError { get; private set; }
    public string LastNote { get; private set; }

    public bool Attach(int processId, long moduleBase)
    {
        RestoreAll();
        Detach();

        if (moduleBase == 0)
        {
            LastError = "could not resolve the client module base";
            return false;
        }

        _handle = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, processId);
        if (_handle == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            LastError = err == 5
                ? "access denied opening the client (win32 5). run ExileCore2 as administrator."
                : "OpenProcess failed: " + new Win32Exception(err).Message;
            return false;
        }

        Attached = true;

        foreach (var site in Table)
        {
            site.Usable = false;
            site.IsPatched = false;
            site.AppliedByUs = false;
            site.Preexisting = false;
            site.Address = IntPtr.Zero;
            site.Original = null;
            site.Patched = null;
        }

        var image = ClientImage.Load(ReadForResolver, moduleBase, out var loadWhy);
        if (image == null)
        {
            LastError = "could not read the client image: " + loadWhy;
            return false;
        }

        LastNote = null;
        var adopted = 0;
        var problems = new List<string>();
        foreach (var site in Table)
        {
            var why = Prepare(site, image, moduleBase);
            if (why != null) { problems.Add($"{site.Id} ({site.Note}): {why}"); continue; }

            var live = Read(site.Address, site.Length);
            if (live == null) { problems.Add($"{site.Id}: could not read the site"); continue; }

            if (Same(live, site.Original)) site.Usable = true;
            else if (Same(live, site.Patched)) { site.Usable = true; site.IsPatched = true; }
            else problems.Add($"{site.Id}: site holds unexpected bytes {Hex(live)}");

            if (site.Usable && site.Preexisting) adopted++;
        }

        if (adopted > 0)
            LastNote = $"{adopted} site(s) were already patched when we attached, most likely by another "
                     + "plugin running the same table, so they were adopted rather than rewritten. We will "
                     + "not revert them on the way out, and turning them off here may need a client restart.";

        SeedScratch();

        if (problems.Count > 0)
        {
            LastError = $"{problems.Count} of {Table.Length} sites unusable. " + string.Join(" | ", problems);
            return false;
        }

        LastError = null;
        return true;
    }

    private string Prepare(PatchSite site, ClientImage image, long moduleBase)
    {
        long rva;
        string why;

        if (site.Signature != null)
        {
            rva = image.ResolveSignature(site.Signature, out why);

            if (rva == 0 && site.Kind == PatchKind.Nop)
            {
                var masked = site.MaskLen > 0;
                var already = image.ResolveSignature(site.Signature, masked ? site.MaskFrom : site.SigOffset, masked ? site.MaskLen : site.Length, out _, masked ? site.Length : 0);
                if (already != 0) { rva = already; site.Preexisting = true; why = null; }
            }

            if (rva == 0) return why;
            rva += site.SigOffset;
        }
        else
        {
            rva = image.ResolveAnchor(site.Anchor, out why);
            if (rva == 0) return why;
        }

        site.Address = new IntPtr(moduleBase + rva);

        var original = Read(site.Address, site.Length);
        if (original == null) return "could not read the site";

        switch (site.Kind)
        {
            case PatchKind.Nop:
                site.Patched = new byte[site.Length];
                for (var i = 0; i < site.Length; i++) site.Patched[i] = 0x90;

                if (site.Preexisting && Same(original, PatternWindow(site))) site.Preexisting = false;

                if (!site.Preexisting) { site.Original = original; return null; }

                if (!Same(original, site.Patched))
                    return $"only matched with the patch window masked, but the bytes there are {Hex(original)}";

                site.Original = PatternWindow(site);
                return null;

            case PatchKind.RetargetFloat:
            {
                if (site.Length != 8) return "a float retarget site must be 8 bytes";
                if (original[0] != 0xF3 || original[1] != 0x0F || original[2] != 0x10 || (original[3] & 0xC7) != 0x05)
                    return $"expected movss xmm,[rip+d32], got {Hex(original)}";
                if (site.Slot < 0 || site.Slot >= ScratchSlots) return "float retarget site has no scratch slot";
                if (!EnsureScratch(moduleBase)) return LastError;

                var next = moduleBase + rva + 8;
                var stock = Read(new IntPtr(next + BitConverter.ToInt32(original, 4)), 4);
                if (stock == null) return "could not read the stock constant";
                site.Stock = BitConverter.ToSingle(stock, 0);
                if (!(Math.Abs(site.Stock - site.Expect) <= 0.001f))
                    return $"loads {site.Stock}, expected {site.Expect} - already redirected by another plugin, or the game changed";

                var disp = _scratch.ToInt64() + site.Slot * 4 - next;
                if (disp > int.MaxValue || disp < int.MinValue) return "scratch page is out of rip relative range";

                site.Original = original;
                site.Patched = new byte[8];
                Buffer.BlockCopy(original, 0, site.Patched, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes((int)disp), 0, site.Patched, 4, 4);
                return null;
            }

            case PatchKind.Replace:
            {
                if (site.From == null || site.To == null
                    || site.From.Length != site.Length || site.To.Length != site.Length)
                    return "a replace site needs From and To of exactly Length bytes";

                site.Original = (byte[])site.From.Clone();
                site.Patched = (byte[])site.To.Clone();
                return null;
            }

            case PatchKind.RetAtEntry:
            {
                var restored = Same(original, site.Guard);
                var alreadyPatched = original[0] == 0xC3 && TailMatches(original, site.Guard);
                if (!restored && !alreadyPatched) return $"prologue mismatch, got {Hex(original)}";

                site.Original = (byte[])site.Guard.Clone();
                site.Patched = (byte[])site.Guard.Clone();
                site.Patched[0] = 0xC3;
                return null;
            }
        }

        return "unknown patch kind";
    }

    private static byte[] PatternWindow(PatchSite site)
    {
        var toks = site.Signature.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var bytes = new byte[site.Length];
        for (var i = 0; i < site.Length; i++)
        {
            var t = site.SigOffset + i;
            if (t >= toks.Length || toks[t] == "??") return null;
            bytes[i] = Convert.ToByte(toks[t], 16);
        }

        return bytes;
    }

    private static bool TailMatches(byte[] live, byte[] guard)
    {
        for (var i = 1; i < guard.Length; i++)
            if (live[i] != guard[i]) return false;
        return true;
    }

    private static string Hex(byte[] b) => b == null ? "<null>" : BitConverter.ToString(b).Replace('-', ' ');

    public bool Set(PatchId id, bool enabled)
    {
        if (!Attached) return false;

        if (_lastAttempt.TryGetValue(id, out var prev) && prev == enabled) return true;
        _lastAttempt[id] = enabled;

        var ok = true;
        foreach (var site in Table)
        {
            if (site.Id != id || !site.Usable) continue;
            ok &= WriteSite(site, enabled);
        }

        return ok;
    }

    public void RestoreAll()
    {
        if (!Attached) return;

        foreach (var site in Table)
        {
            if (site.Usable && site.IsPatched && site.AppliedByUs)
                WriteSite(site, false);
        }

        _lastAttempt.Clear();
    }

    public void Verify(PatchId id)
    {
        if (!Attached) return;

        foreach (var site in Table)
        {
            if (site.Id != id) continue;

            if (site.Original == null)
            {
                if (site.Patched == null) continue;

                var bytes = Read(site.Address, site.Patched.Length);
                if (bytes != null && !Same(bytes, site.Patched))
                {
                    site.IsPatched = false;
                    site.Usable = false;
                }

                continue;
            }

            var live = Read(site.Address, site.Original.Length);
            if (live == null) continue;

            bool patched;
            if (Same(live, site.Patched)) patched = true;
            else if (Same(live, site.Original)) patched = false;
            else { site.Usable = false; continue; }

            if (patched == site.IsPatched) continue;

            site.IsPatched = patched;
            site.AppliedByUs = false;
            _lastAttempt.Remove(id);
        }
    }

    public bool IsApplied(PatchId id)
    {
        var any = false;
        foreach (var site in Table)
        {
            if (site.Id != id) continue;
            if (!site.Usable || !site.IsPatched) return false;
            any = true;
        }

        return any;
    }

    public bool WriteFloats(long address, params float[] values)
    {
        if (!Attached) return false;

        var raw = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
            Buffer.BlockCopy(BitConverter.GetBytes(values[i]), 0, raw, i * 4, 4);

        if (WriteProcessMemory(_handle, new IntPtr(address), raw, raw.Length, out var wrote)
            && wrote.ToInt64() == raw.Length)
            return true;

        LastError = $"data write at {address:X} failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
        return false;
    }

    private static readonly (PatchId Id, string Label)[] StatusLabels =
    {
        (PatchId.BlockCrashLog,      "Crash report"),
        (PatchId.KillAtlasFog,       "Atlas fog"),
        (PatchId.ForceAtlasFog,      "Atlas full fog"),
        (PatchId.UnlockAtlasZoomOut, "Atlas zoom out"),
        (PatchId.UnlockAtlasZoomIn,  "Atlas zoom in"),
    };

    public IEnumerable<(string Label, PatchState State)> Status()
    {
        foreach (var (id, label) in StatusLabels)
            yield return (label, StateOf(id));
    }

    private PatchState StateOf(PatchId id)
    {
        var found = false;
        var allPatched = true;
        foreach (var site in Table)
        {
            if (site.Id != id) continue;
            found = true;
            if (!site.Usable) return PatchState.Failed;
            if (!site.IsPatched) allPatched = false;
        }

        if (!found) return PatchState.Failed;
        return allPatched ? PatchState.Patched : PatchState.Off;
    }

    public void Dispose()
    {
        RestoreAll();
        Detach();
    }

    private void Detach()
    {
        if (_handle != IntPtr.Zero)
        {
            if (_scratch != IntPtr.Zero)
            {
                var stillPointed = false;
                foreach (var site in Table)
                    if (site.Kind == PatchKind.RetargetFloat && site.IsPatched) stillPointed = true;

                if (!stillPointed) VirtualFreeEx(_handle, _scratch, UIntPtr.Zero, MemRelease);
                _scratch = IntPtr.Zero;
            }

            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        Attached = false;
        _lastAttempt.Clear();
    }

    private bool WriteSite(PatchSite site, bool enabled)
    {
        var want = enabled ? site.Patched : site.Original;
        var from = enabled ? site.Original : site.Patched;

        if (!enabled && !site.AppliedByUs) return true;

        if (want == null)
        {
            LastError = $"cannot restore {site.Id}, it was already patched when we attached and the "
                      + "original bytes are not recoverable from the signature. restart the client.";
            return false;
        }

        var live = Read(site.Address, want.Length);
        if (live == null) return false;

        if (Same(live, want))
        {
            site.IsPatched = enabled;
            return true;
        }

        if (!Same(live, from))
        {
            site.Usable = false;
            LastError = $"refusing to write {site.Id} @ {site.Address.ToInt64():X}, the bytes there are not what we expect";
            return false;
        }

        if (!Write(site.Address, want)) return false;

        site.IsPatched = enabled;
        site.AppliedByUs = enabled;
        return true;
    }

    private byte[] ReadForResolver(long address, int size)
    {
        var buffer = new byte[size];
        return ReadProcessMemory(_handle, new IntPtr(address), buffer, size, out var got)
               && got.ToInt64() == size
            ? buffer
            : null;
    }

    private byte[] Read(IntPtr address, int size)
    {
        var buffer = new byte[size];
        if (ReadProcessMemory(_handle, address, buffer, size, out var read) && read.ToInt64() == size)
            return buffer;

        LastError = $"read at {address.ToInt64():X} failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
        return null;
    }

    private bool Write(IntPtr address, byte[] bytes)
    {
        var size = new UIntPtr((uint)bytes.Length);
        if (!VirtualProtectEx(_handle, address, size, PageExecuteReadWrite, out var old))
        {
            LastError = $"VirtualProtectEx at {address.ToInt64():X} failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        var wrote = WriteProcessMemory(_handle, address, bytes, bytes.Length, out var written)
                    && written.ToInt64() == bytes.Length;
        var err = wrote ? 0 : Marshal.GetLastWin32Error();

        VirtualProtectEx(_handle, address, size, old, out _);
        FlushInstructionCache(_handle, address, size);

        if (!wrote)
        {
            LastError = err == 5
                ? "write denied (win32 5). run ExileCore2 as administrator."
                : $"write at {address.ToInt64():X} failed: " + new Win32Exception(err).Message;
        }

        return wrote;
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, int size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, int size, out IntPtr bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtectEx(IntPtr process, IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);
}

internal sealed class ClientImage
{
    private readonly Func<long, int, byte[]> _read;
    private readonly long _base;
    private readonly List<(uint Rva, int Size, bool Exec, bool Write)> _sections = new();
    private readonly Dictionary<uint, byte[]> _cache = new();

    private uint _textRva;
    private int _textSize;
    private uint _pdataRva;
    private int _pdataSize;

    private ClientImage(Func<long, int, byte[]> read, long moduleBase)
    {
        _read = read;
        _base = moduleBase;
    }

    public static ClientImage Load(Func<long, int, byte[]> read, long moduleBase, out string why)
    {
        why = null;
        var img = new ClientImage(read, moduleBase);

        var hdr = read(moduleBase, 0x1000);
        if (hdr == null || hdr.Length < 0x1000) { why = "could not read the PE headers"; return null; }

        var peOff = BitConverter.ToInt32(hdr, 0x3C);
        if (peOff <= 0 || peOff > 0xF00 || BitConverter.ToUInt32(hdr, peOff) != 0x00004550)
        { why = "bad PE signature"; return null; }

        var coff = peOff + 4;
        int nsec = BitConverter.ToUInt16(hdr, coff + 2);
        int optsz = BitConverter.ToUInt16(hdr, coff + 16);
        var opt = coff + 20;
        if (BitConverter.ToUInt16(hdr, opt) != 0x20B) { why = "not a PE32+ image"; return null; }

        var excDir = opt + 112 + 3 * 8;
        img._pdataRva = BitConverter.ToUInt32(hdr, excDir);
        img._pdataSize = (int)BitConverter.ToUInt32(hdr, excDir + 4);
        if (img._pdataRva == 0 || img._pdataSize < 12) { why = "no exception directory"; return null; }

        var sh = opt + optsz;
        for (var i = 0; i < nsec; i++)
        {
            var o = sh + i * 40;
            if (o + 40 > hdr.Length) break;
            var vsize = (int)BitConverter.ToUInt32(hdr, o + 8);
            var vaddr = BitConverter.ToUInt32(hdr, o + 12);
            var chars = BitConverter.ToUInt32(hdr, o + 36);
            if (vsize <= 0) continue;
            var exec = (chars & 0x20000000) != 0;
            var write = (chars & 0x80000000) != 0;
            img._sections.Add((vaddr, vsize, exec, write));
            if (exec && img._textSize == 0) { img._textRva = vaddr; img._textSize = vsize; }
        }

        if (img._textSize == 0) { why = "no executable section"; return null; }
        if (img.Section(img._textRva) == null) { why = "could not read the code section"; return null; }
        return img;
    }

    public long ResolveSignature(string pattern, out string why) => ResolveSignature(pattern, -1, 0, out why);

    public long ResolveSignature(string pattern, int maskFrom, int maskLen, out string why, int block = 0)
    {
        why = null;
        var toks = pattern.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var need = new int[toks.Length];
        for (var i = 0; i < toks.Length; i++)
            need[i] = toks[i] == "??" ? -1 : Convert.ToInt32(toks[i], 16);

        var unmasked = (int[])need.Clone();
        for (var i = maskFrom; maskFrom >= 0 && i < maskFrom + maskLen && i < need.Length; i++)
            need[i] = -1;

        var lead = Array.FindIndex(need, n => n >= 0);
        if (lead < 0) { why = "pattern has no fixed byte"; return 0; }

        var code = Section(_textRva);
        if (code == null) { why = "could not read the code section"; return 0; }

        long hit = 0;
        var hits = 0;
        var first = (byte)need[lead];
        for (var i = 0; i + need.Length <= code.Length; i++)
        {
            if (code[i + lead] != first) continue;
            var ok = true;
            for (var j = lead + 1; j < need.Length; j++)
                if (need[j] >= 0 && code[i + j] != need[j]) { ok = false; break; }
            if (!ok) continue;
            if (block > 0 && !BlocksIntact(code, i, unmasked, maskFrom, maskLen, block)) continue;
            if (++hits > 1) { why = $"pattern matched {hits}+ times, wanted exactly 1"; return 0; }
            hit = _textRva + i;
        }

        if (hits != 1) { why = "pattern not found"; return 0; }
        return hit;
    }

    private static bool BlocksIntact(byte[] code, int at, int[] need, int maskFrom, int maskLen, int block)
    {
        for (var start = maskFrom; start < maskFrom + maskLen; start += block)
        {
            var stock = true;
            var nopped = true;
            for (var j = start; j < start + block; j++)
            {
                if (need[j] >= 0 && code[at + j] != need[j]) stock = false;
                if (code[at + j] != 0x90) nopped = false;
            }

            if (!stock && !nopped) return false;
        }

        return true;
    }

    public long ResolveAnchor(string anchor, out string why)
    {
        why = null;

        var needle = Encoding.Unicode.GetBytes(anchor);
        var strRvas = new List<long>();
        foreach (var s in _sections)
        {
            if (s.Exec) continue;
            var buf = Section(s.Rva);
            if (buf == null) continue;
            for (var at = IndexOf(buf, needle, 0); at >= 0; at = IndexOf(buf, needle, at + 1))
                strRvas.Add(s.Rva + at);
        }
        if (strRvas.Count == 0) { why = $"anchor \"{anchor}\" not found"; return 0; }

        var code = Section(_textRva);
        if (code == null) { why = "could not read the code section"; return 0; }

        long leaRva = 0;
        var leaHits = 0;
        for (var k = 0; k + 7 <= code.Length; k++)
        {
            if (code[k] != 0x48 && code[k] != 0x4C) continue;
            if (code[k + 1] != 0x8D) continue;
            if ((code[k + 2] & 0xC7) != 0x05) continue;
            var disp = BitConverter.ToInt32(code, k + 3);
            if (!strRvas.Contains(_textRva + k + 7 + disp)) continue;
            leaHits++;
            leaRva = _textRva + k;
        }
        if (leaHits != 1)
        {
            why = $"anchor \"{anchor}\" referenced by {leaHits} lea sites, wanted exactly 1";
            return 0;
        }

        var pdata = Section(_pdataRva);
        if (pdata == null) { why = "could not read .pdata"; return 0; }

        var lo = 0;
        var hi = _pdataSize / 12 - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var begin = BitConverter.ToUInt32(pdata, mid * 12);
            var end = BitConverter.ToUInt32(pdata, mid * 12 + 4);
            if (leaRva < begin) hi = mid - 1;
            else if (leaRva >= end) lo = mid + 1;
            else return begin;
        }

        why = $"no .pdata entry contains the lea at {leaRva:X}";
        return 0;
    }

    private byte[] Section(uint rva)
    {
        if (_cache.TryGetValue(rva, out var got)) return got;

        var size = 0;
        foreach (var s in _sections)
            if (s.Rva == rva) { size = s.Size; break; }
        if (rva == _pdataRva && size == 0) size = _pdataSize;
        if (size == 0) return null;

        var buf = ReadBig(_base + rva, size);
        _cache[rva] = buf;
        return buf;
    }

    private byte[] ReadBig(long addr, int size)
    {
        const int chunk = 4 << 20;
        var buf = new byte[size];
        for (var o = 0; o < size; o += chunk)
        {
            var n = Math.Min(chunk, size - o);
            var part = _read(addr + o, n);
            if (part == null || part.Length < n) return null;
            Buffer.BlockCopy(part, 0, buf, o, n);
        }
        return buf;
    }

    private static int IndexOf(byte[] hay, byte[] needle, int from)
    {
        var last = hay.Length - needle.Length;
        for (var i = from; i <= last; i++)
        {
            var j = 0;
            while (j < needle.Length && hay[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}

#endregion
