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

internal sealed record ModuleDef(string Name, Func<ExileMapsLiteSettings, bool> IsEnabled, Action<ExileMapsLiteSettings, bool> SetEnabled, Func<ExileMapsLite, AtlasModule> Create);
