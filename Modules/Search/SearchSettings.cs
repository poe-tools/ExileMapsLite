using System.Numerics;
using System.Windows.Forms;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

public class SearchSettings
{
    public bool Enabled;
    public bool HookIngameSearch = true, HighlightMatches = true, HideCompleted;
    public int HighlightArgb = unchecked((int)0xFFFFD700);
    public HotkeyNodeV2 ToggleHotkey = new(Keys.None);
}
