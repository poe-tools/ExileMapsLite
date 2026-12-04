using System.Drawing;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

public class ExileMapsLiteSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(false);

    [Menu("Draw mode", "Performance - flat shapes and straight lines. Graphical - game curves, outlines")]
    public ListNode Mode { get; set; } = new() { Values = ["Performance", "Graphical"], Value = "Performance" };

    [Menu("Refresh interval (ms)", "How often node state is re-read from the atlas")]
    public RangeNode<int> RefreshMs { get; set; } = new(1000, 250, 5000);

    public NodeSettings Nodes { get; set; } = new();
    public ConnectionSettings Connections { get; set; } = new();
    public ContentSettings Content { get; set; } = new();

    public bool Graphical => Mode.Value == "Graphical";
}

[Submenu]
public class NodeSettings
{
    public ToggleNode Show { get; set; } = new(true);
    public RangeNode<float> Radius { get; set; } = new(6f, 2f, 20f);
    public ToggleNode ShowHidden { get; set; } = new(true);
    public ToggleNode ShowLocked { get; set; } = new(true);
    public ToggleNode ShowUnlocked { get; set; } = new(true);
    public ToggleNode ShowVisited { get; set; } = new(true);
    public ColorNode HiddenColor { get; set; } = new(Color.FromArgb(140, 90, 90, 90));
    public ColorNode LockedColor { get; set; } = new(Color.FromArgb(200, 200, 60, 60));
    public ColorNode UnlockedColor { get; set; } = new(Color.FromArgb(220, 230, 230, 230));
    public ColorNode VisitedColor { get; set; } = new(Color.FromArgb(200, 60, 200, 90));
    public ColorNode OutlineColor { get; set; } = new(Color.FromArgb(220, 0, 0, 0));
}

[Submenu]
public class ConnectionSettings
{
    public ToggleNode Show { get; set; } = new(true);
    public RangeNode<float> Width { get; set; } = new(2f, 1f, 8f);
    public ColorNode HiddenColor { get; set; } = new(Color.FromArgb(70, 90, 90, 90));
    public ColorNode LockedColor { get; set; } = new(Color.FromArgb(120, 200, 60, 60));
    public ColorNode UnlockedColor { get; set; } = new(Color.FromArgb(150, 230, 230, 230));
    public ColorNode VisitedColor { get; set; } = new(Color.FromArgb(120, 60, 200, 90));
}

[Submenu]
public class ContentSettings
{
    public ToggleNode Show { get; set; } = new(true);
    public RangeNode<float> PipRadius { get; set; } = new(3.5f, 1.5f, 10f);
    public ColorNode Breach { get; set; } = new(Color.FromArgb(220, 166, 90, 255));
    public ColorNode Delirium { get; set; } = new(Color.FromArgb(220, 220, 220, 220));
    public ColorNode Expedition { get; set; } = new(Color.FromArgb(220, 166, 177, 255));
    public ColorNode Ritual { get; set; } = new(Color.FromArgb(220, 178, 34, 34));
    public ColorNode Abyss { get; set; } = new(Color.FromArgb(220, 178, 22, 200));
    public ColorNode Boss { get; set; } = new(Color.FromArgb(230, 0, 208, 255));
    public ColorNode Other { get; set; } = new(Color.FromArgb(200, 255, 200, 0));
}
