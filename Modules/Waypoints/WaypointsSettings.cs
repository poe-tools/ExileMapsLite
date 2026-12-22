using System.Windows.Forms;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

public class Waypoint
{
    public string Name;
    public int Argb;
    public bool Show = true;
}

public class WaypointsSettings
{
    public bool Enabled;
    public bool ShowWaypoints = true, ShowArrows = true, InvertArrowLabels = true, ShowPaths = true, AutoRemoveCompleted = true;
    public float LineWidth = 5, DashLength = 20, DashGap = 10, ArrowMinDistance = 640;
    public HotkeyNodeV2 AddHotkey = new(Keys.Insert), DeleteHotkey = new(Keys.Delete);
    public Dictionary<string, Dictionary<string, Waypoint>> Waypoints = [];
}
