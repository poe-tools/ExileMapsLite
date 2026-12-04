using System.Numerics;
using System.Runtime.InteropServices;

namespace ExileMapsLite;

[StructLayout(LayoutKind.Explicit)]
internal struct WorldMapEndgamePage
{
    [FieldOffset(0x310)] public long ConnectionsOwner;
}

[StructLayout(LayoutKind.Explicit)]
internal struct WorldMapConnections
{
    public const int OffsetInOwner = 0x1810;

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
