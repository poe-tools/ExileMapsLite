using System.Drawing;
using System.Numerics;
using ExileCore2.PoEMemory.MemoryObjects;

namespace ExileMapsLite;

internal abstract class AtlasModule : IDisposable
{
    protected AtlasModule(ExileMapsLite host) { Host = host; }

    protected ExileMapsLite Host { get; }

    public virtual void Tick(in ModuleFrame f) { }

    public virtual void Render(in ModuleFrame f) { }

    public virtual void AreaChange() { }

    public virtual void DrawSettings() { }

    public virtual void Dispose() { }
}

internal readonly record struct ModuleFrame(StaticAtlas Static, DynAtlas Dyn, Vector2[] Screen, Camera.CameraSnapshot Camera, RectangleF Bounds, Vector2 Window, bool AtlasVisible);

internal static class SearchField
{
    public const byte Map = 0, Biome = 1, Content = 2, Mod = 3, Reward = 4, State = 5, Unit = 6, Power = 7, Rumour = 8, Waypoint = 9, List = 10, Any = 255;

    public static readonly string[] Names = ["map", "biome", "content", "mod", "reward", "state", "unit", "power", "rumour", "wp", "list"];

    public static byte Parse(string prefix)
    {
        if (string.Equals(prefix, "rumor", StringComparison.OrdinalIgnoreCase))
            return Rumour;
        for (int i = 0; i < Names.Length; i++)
            if (string.Equals(prefix, Names[i], StringComparison.OrdinalIgnoreCase))
                return (byte)i;
        return Any;
    }
}

internal sealed class SearchSink
{
    internal readonly List<(byte Field, string Text)> Items = [];

    public void Add(byte field, string text)
    {
        if (!string.IsNullOrEmpty(text))
            Items.Add((field, text));
    }
}

internal interface ISearchSource
{
    int SearchRevision { get; }

    void AddSearchText(int nodeId, SearchSink sink);

    bool SearchUnread(int nodeId);
}

internal sealed record ModuleDef(string Name, Func<ExileMapsLiteSettings, bool> IsEnabled, Action<ExileMapsLiteSettings, bool> SetEnabled, Func<ExileMapsLite, AtlasModule> Create);
