using System.Windows.Forms;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

public class PlaylistStop
{
    public int X, Y;
}

public class Playlist
{
    public string Id, Name;
    public int Argb;
    public bool Show = true;
    public List<PlaylistStop> Stops = [];
}

public class LeaguePlaylists
{
    public string ActiveId;
    public List<Playlist> Lists = [];
}

public class PlaylistsSettings
{
    public bool Enabled;
    public bool ShowPlaylists = true, ShowPaths = true, ShowNumbers = true, ShowArrow = true, AutoRemoveCompleted = true;
    public float LineWidth = 5, ArrowMinDistance = 640;
    public HotkeyNodeV2 AddHotkey = new(Keys.None), RemoveHotkey = new(Keys.None);
    public Dictionary<string, LeaguePlaylists> Leagues = [];
}
