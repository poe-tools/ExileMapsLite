using System.Drawing;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

public class ExileMapsLiteSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(false);

    [Menu("Graphical mode", "Off - every 3rd curve point, flat circles. On - every curve point, outlines, smoother circles")]
    public ToggleNode Graphical { get; set; } = new(false);

    [Menu("Refresh interval (ms)", "How often node state is re-read from the atlas")]
    public RangeNode<int> RefreshMs { get; set; } = new(1000, 250, 5000);

    public NodeSettings Nodes { get; set; } = new();
    public ConnectionSettings Connections { get; set; } = new();
    public ContentSettings Content { get; set; } = new();
    public NameSettings Names { get; set; } = new();
    public CacheSettings Cache { get; set; } = new();
    public PerformanceSettings Performance { get; set; } = new();
}

public partial class ExileMapsLite
{
    #region Tabs

    static readonly string[] TabNames = { "Nodes", "Connections", "Content", "Names", "Cache", "Performance" };

    readonly List<ISettingsHolder> generalHolders = new();
    readonly Dictionary<string, ISettingsHolder> tabHolders = new(StringComparer.OrdinalIgnoreCase);
    readonly SettingsDrawContext settingsCtx = new();
    int tabsDrawerCount = -1;

    public override void DrawSettings()
    {
        try
        {
            if (tabsDrawerCount != Drawers.Count) RebuildTabs();
            if (!ImGui.BeginTabBar("##exilemapslite_tabs")) return;
            try
            {
                if (ImGui.BeginTabItem("General"))
                {
                    try { DrawHolders(generalHolders); }
                    finally { ImGui.EndTabItem(); }
                }
                for (var i = 0; i < TabNames.Length; i++)
                {
                    if (!ImGui.BeginTabItem(TabNames[i])) continue;
                    try
                    {
                        if (tabHolders.TryGetValue(TabNames[i], out var holder)) DrawHolders(holder.Children);
                    }
                    finally { ImGui.EndTabItem(); }
                }
            }
            finally { ImGui.EndTabBar(); }
        }
        catch (Exception ex)
        {
            LogError($"ExileMapsLite settings tabs failed, falling back to flat list: {ex.Message}");
            base.DrawSettings();
        }
    }

    void RebuildTabs()
    {
        generalHolders.Clear();
        tabHolders.Clear();
        for (var i = 0; i < Drawers.Count; i++)
        {
            var holder = Drawers[i];
            if (holder == null || string.IsNullOrEmpty(holder.Name)) continue;
            if (Array.FindIndex(TabNames, n => string.Equals(n, holder.Name, StringComparison.OrdinalIgnoreCase)) >= 0) tabHolders[holder.Name] = holder;
            else if (!string.Equals(holder.Name, "Enable", StringComparison.OrdinalIgnoreCase)) generalHolders.Add(holder);
        }
        tabsDrawerCount = Drawers.Count;
    }

    void DrawHolders(IList<ISettingsHolder> holders)
    {
        if (holders == null) return;
        for (var i = 0; i < holders.Count; i++) holders[i]?.Draw(settingsCtx);
    }

    #endregion
}

[Submenu]
public class NodeSettings
{
    [Menu("Show nodes", "Draw a dot on every atlas node")]
    public ToggleNode Show { get; set; } = new(true);
    [Menu("Node radius", "Dot size in pixels")]
    public RangeNode<float> Radius { get; set; } = new(6f, 2f, 20f);
    [Menu("Show hidden", "Nodes the game draws but you cannot reach yet")]
    public ToggleNode ShowHidden { get; set; } = new(true);
    [Menu("Show locked", "Nodes you can see but have not unlocked")]
    public ToggleNode ShowLocked { get; set; } = new(true);
    [Menu("Show unlocked", "Nodes you can enter now")]
    public ToggleNode ShowUnlocked { get; set; } = new(true);
    [Menu("Show visited", "Nodes you have already entered or completed")]
    public ToggleNode ShowVisited { get; set; } = new(true);
    [Menu("Hidden color", "Dot color for hidden nodes")]
    public ColorNode HiddenColor { get; set; } = new(Color.FromArgb(140, 90, 90, 90));
    [Menu("Locked color", "Dot color for locked nodes")]
    public ColorNode LockedColor { get; set; } = new(Color.FromArgb(200, 200, 60, 60));
    [Menu("Unlocked color", "Dot color for unlocked nodes")]
    public ColorNode UnlockedColor { get; set; } = new(Color.FromArgb(220, 230, 230, 230));
    [Menu("Visited color", "Dot color for visited nodes")]
    public ColorNode VisitedColor { get; set; } = new(Color.FromArgb(200, 60, 200, 90));
    [Menu("Outline color", "Outline of dots and content pips, Graphical mode only")]
    public ColorNode OutlineColor { get; set; } = new(Color.FromArgb(220, 0, 0, 0));
}

[Submenu]
public class ConnectionSettings
{
    [Menu("Show connections", "Draw the lines between nodes")]
    public ToggleNode Show { get; set; } = new(true);
    [Menu("Line width", "Line thickness in pixels")]
    public RangeNode<float> Width { get; set; } = new(2f, 1f, 8f);
    [Menu("Hidden color", "Line color when both ends are hidden")]
    public ColorNode HiddenColor { get; set; } = new(Color.FromArgb(70, 90, 90, 90));
    [Menu("Locked color", "Line color when the best end is locked")]
    public ColorNode LockedColor { get; set; } = new(Color.FromArgb(120, 200, 60, 60));
    [Menu("Unlocked color", "Line color when the best end is unlocked")]
    public ColorNode UnlockedColor { get; set; } = new(Color.FromArgb(150, 230, 230, 230));
    [Menu("Visited color", "Line color when an end is visited")]
    public ColorNode VisitedColor { get; set; } = new(Color.FromArgb(120, 60, 200, 90));
}

[Submenu]
public class ContentSettings
{
    [Menu("Show content", "Draw a colored pip per node content")]
    public ToggleNode Show { get; set; } = new(true);
    [Menu("Pip radius", "Pip size in pixels")]
    public RangeNode<float> PipRadius { get; set; } = new(3.5f, 1.5f, 10f);
    [Menu("Breach color")]
    public ColorNode Breach { get; set; } = new(Color.FromArgb(220, 166, 90, 255));
    [Menu("Delirium color")]
    public ColorNode Delirium { get; set; } = new(Color.FromArgb(220, 220, 220, 220));
    [Menu("Expedition color")]
    public ColorNode Expedition { get; set; } = new(Color.FromArgb(220, 166, 177, 255));
    [Menu("Ritual color")]
    public ColorNode Ritual { get; set; } = new(Color.FromArgb(220, 178, 34, 34));
    [Menu("Abyss color")]
    public ColorNode Abyss { get; set; } = new(Color.FromArgb(220, 178, 22, 200));
    [Menu("Boss color")]
    public ColorNode Boss { get; set; } = new(Color.FromArgb(230, 0, 208, 255));
    [Menu("Other color", "Content without its own color")]
    public ColorNode Other { get; set; } = new(Color.FromArgb(200, 255, 200, 0));

    internal Color ColorOf(ContentKind kind) => kind switch
    {
        ContentKind.Boss => Boss,
        ContentKind.Breach => Breach,
        ContentKind.Delirium => Delirium,
        ContentKind.Expedition => Expedition,
        ContentKind.Ritual => Ritual,
        ContentKind.Abyss => Abyss,
        _ => Other,
    };
}

[Submenu]
public class NameSettings
{
    [Menu("Show names", "Draw the map name under each node, for the node states shown in Nodes")]
    public ToggleNode Show { get; set; } = new(true);
    [Menu("Names on hidden", "Also name nodes you cannot reach yet")]
    public ToggleNode ShowHidden { get; set; } = new(false);
    [Menu("Text scale", "Size relative to the overlay font")]
    public RangeNode<float> Scale { get; set; } = new(1f, 0.5f, 2.5f);
    [Menu("Offset", "Pixels between the node dot and the name")]
    public RangeNode<int> Offset { get; set; } = new(2, -40, 40);
    [Menu("Text color")]
    public ColorNode Color { get; set; } = new(System.Drawing.Color.FromArgb(255, 230, 230, 230));
    [Menu("Outline", "Dark ring around the letters - 4 corners, or 8 directions in Graphical mode")]
    public ToggleNode Outline { get; set; } = new(true);
    [Menu("Outline color")]
    public ColorNode OutlineColor { get; set; } = new(System.Drawing.Color.FromArgb(255, 0, 0, 0));
    [Menu("Background", "Solid box behind the name")]
    public ToggleNode Background { get; set; } = new(false);
    [Menu("Background color")]
    public ColorNode BackgroundColor { get; set; } = new(System.Drawing.Color.FromArgb(180, 0, 0, 0));
    [Menu("Border", "Frame around the name box")]
    public ToggleNode Border { get; set; } = new(false);
    [Menu("Border color")]
    public ColorNode BorderColor { get; set; } = new(System.Drawing.Color.FromArgb(255, 230, 230, 230));
    [Menu("Border thickness", "Frame line width in pixels")]
    public RangeNode<float> BorderThickness { get; set; } = new(1f, 1f, 5f);
    [Menu("Corner rounding", "Shared by the background and the border")]
    public RangeNode<float> Rounding { get; set; } = new(2f, 0f, 10f);
}

[Submenu]
public class CacheSettings
{
    [Menu("Save on close", "Save the atlas cache to disk when the atlas closes")]
    public ToggleNode SaveOnClose { get; set; } = new(false);
    [Menu("Load on start", "Preload the saved atlas cache for the current league")]
    public ToggleNode LoadOnStart { get; set; } = new(true);
    [Menu("Forget saved cache", "Press twice within 5 seconds: deletes the saved cache file of the current league")]
    public ButtonNode ForgetSaved { get; set; } = new();
    [Menu("Show performance", "Small readout of refresh, save and load timings")]
    public ToggleNode ShowPerf { get; set; } = new(false);
}

[Submenu]
public class PerformanceSettings
{
    [Menu("Load states for offscreen nodes", "Off - node state and content are only re-read for nodes near the screen, the rest keep their last value until you pan to them. On - every node is re-read each refresh, which is much slower")]
    public ToggleNode LoadOffscreenStates { get; set; } = new(false);
}
