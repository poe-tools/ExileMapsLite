using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using ExileCore2.PoEMemory.MemoryObjects;

namespace ExileMapsLite;

public partial class ExileMapsLite
{
    #region Modules

    const long ModuleErrorGapMs = 10000;

    static readonly ModuleDef[] ModuleDefs =
    [
        new("Expedition", s => s.Expedition.Enabled, (s, v) => s.Expedition.Enabled = v, h => new ExpeditionModule(h)),
        new("Waypoints", s => s.Waypoints.Enabled, (s, v) => s.Waypoints.Enabled = v, h => new WaypointsModule(h)),
        new("Ritual", s => s.Ritual.Enabled, (s, v) => s.Ritual.Enabled = v, h => new RitualModule(h)),
        new("Playlists", s => s.Playlists.Enabled, (s, v) => s.Playlists.Enabled = v, h => new PlaylistsModule(h)),
        new("Conquerors", s => s.Conquerors.Enabled, (s, v) => s.Conquerors.Enabled = v, h => new ConquerorsModule(h)),
        new("Search", s => s.Search.Enabled, (s, v) => s.Search.Enabled = v, h => new SearchModule(h)),
    ];

    const int WaypointsIndex = 1;
    const int PlaylistsIndex = 3;

    internal IReadOnlyList<AtlasModule> LiveModules => modules;

    internal PlaylistsModule Playlists => modules[PlaylistsIndex] as PlaylistsModule;

    internal WaypointsModule Waypoints => modules[WaypointsIndex] as WaypointsModule;

    internal string BoundLeague => boundLeague;

    readonly AtlasModule[] modules = new AtlasModule[ModuleDefs.Length];
    readonly bool[] createFailed = new bool[ModuleDefs.Length];
    readonly long[] lastErrorMs = new long[ModuleDefs.Length];
    long moduleTickTicks;

    void SyncModules()
    {
        if (!Settings.Enable)
            return;
        for (int i = 0; i < ModuleDefs.Length; i++)
        {
            bool on = ModuleDefs[i].IsEnabled(Settings);
            if (!on)
            {
                createFailed[i] = false;
                DisposeModule(i);
            }
            else if (modules[i] == null && !createFailed[i])
            {
                try { modules[i] = ModuleDefs[i].Create(this); }
                catch (Exception ex)
                {
                    createFailed[i] = true;
                    LogError($"ExileMapsLite module {ModuleDefs[i].Name} failed to start: {ex.Message}");
                }
            }
        }
    }

    void DisposeModule(int i)
    {
        var m = modules[i];
        if (m == null)
            return;
        modules[i] = null;
        try { m.Dispose(); }
        catch (Exception ex) { LogError($"ExileMapsLite module {ModuleDefs[i].Name} dispose failed: {ex.Message}"); }
    }

    internal void ModuleError(string module, string phase, Exception ex)
    {
        int i = Array.FindIndex(ModuleDefs, d => d.Name == module);
        if (i >= 0)
            ModuleFailed(i, phase, ex);
        else
            LogError($"ExileMapsLite module {module} {phase} failed: {ex.Message}");
    }

    void ModuleFailed(int i, string phase, Exception ex)
    {
        long now = Environment.TickCount64;
        if (now - lastErrorMs[i] < ModuleErrorGapMs && lastErrorMs[i] != 0)
            return;
        lastErrorMs[i] = now;
        LogError($"ExileMapsLite module {ModuleDefs[i].Name} {phase} failed: {ex.Message}");
    }

    void TickModules(bool atlasVisible)
    {
        long t = Stopwatch.GetTimestamp();
        var frame = new ModuleFrame(cache.Static, cache.Dyn, [], null, default, Vector2.Zero, atlasVisible);
        for (int i = 0; i < modules.Length; i++)
        {
            var m = modules[i];
            if (m == null)
                continue;
            try { m.Tick(frame); }
            catch (Exception ex) { ModuleFailed(i, "tick", ex); }
        }
        moduleTickTicks = atlasVisible && GameController.Window.IsForeground() ? moduleTickTicks + Stopwatch.GetTimestamp() - t : 0;
    }

    void RenderModules(StaticAtlas st, DynAtlas dy, Vector2[] screen, Camera.CameraSnapshot cam, RectangleF bounds, Vector2 size)
    {
        long t = Stopwatch.GetTimestamp();
        var frame = new ModuleFrame(st, dy, screen, cam, bounds, size, true);
        for (int i = 0; i < modules.Length; i++)
        {
            var m = modules[i];
            if (m == null)
                continue;
            try { m.Render(frame); }
            catch (Exception ex) { ModuleFailed(i, "render", ex); }
        }
        AtlasPerf.Record("modules", Stopwatch.GetTimestamp() - t + moduleTickTicks);
        moduleTickTicks = 0;
    }

    void AreaChangeModules()
    {
        for (int i = 0; i < modules.Length; i++)
        {
            var m = modules[i];
            if (m == null)
                continue;
            try { m.AreaChange(); }
            catch (Exception ex) { ModuleFailed(i, "area change", ex); }
        }
    }

    void ShutdownModules()
    {
        for (int i = 0; i < modules.Length; i++)
            DisposeModule(i);
    }

    void DrawModulesSection()
    {
        ImGui.SeparatorText("Modules");
        for (int i = 0; i < ModuleDefs.Length; i++)
        {
            var def = ModuleDefs[i];
            bool on = def.IsEnabled(Settings);
            if (ImGui.Checkbox($"{def.Name}##module_{def.Name}", ref on))
                def.SetEnabled(Settings, on);
        }
    }

    void DrawModuleTab(int index)
    {
        var m = modules[index];
        if (m == null)
        {
            ImGui.BeginDisabled();
            ImGui.TextUnformatted("Module is not running (enable Lite, or see the log if it failed to start)");
            ImGui.EndDisabled();
            return;
        }
        try { m.DrawSettings(); }
        catch (Exception ex) { ModuleFailed(index, "settings", ex); }
    }

    #endregion
}
