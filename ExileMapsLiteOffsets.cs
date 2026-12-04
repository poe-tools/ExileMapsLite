using System.Numerics;
using System.Runtime.InteropServices;

namespace ExileMapsLite;

[StructLayout(LayoutKind.Explicit)]
public struct WorldMapEndgamePage
{
    // object that embeds WorldMapConnections, AtlasPanel.Address is the page
    [FieldOffset(0x310)] public long Owner;
}

public static class WorldMapOwner
{
    // WorldMapConnections lives inside the owner - add, never deref
    public const int Connections = 0x1810;
}

[StructLayout(LayoutKind.Explicit)]
public struct WorldMapConnections
{
    // ConnectionRecord array, 184-byte stride
    [FieldOffset(0x3E8)] public long Records;
    [FieldOffset(0x3F0)] public long Capacity;
    [FieldOffset(0x3F8)] public long Count;
}

[StructLayout(LayoutKind.Explicit, Size = 184)]
public struct ConnectionRecord
{
    // back pointer to the embedded WorldMapConnections, used to validate the layout
    [FieldOffset(0)] public long Connections;
    // control point before the start
    [FieldOffset(56)] public Vector4 P0;
    // start node world position
    [FieldOffset(72)] public Vector4 P1;
    // end node world position
    [FieldOffset(88)] public Vector4 P2;
    // control point after the end
    [FieldOffset(104)] public Vector4 P3;
    // game tessellation, ceil(|P2-P1| / 100) + 1
    [FieldOffset(172)] public int Segments;
}
