namespace ExileMapsLite;

public class ConquerorsSettings
{
    public bool Enabled;
    public bool ShowUnits = true;
    public bool ReplaceName;
    public bool ShowCost = true;
    public bool ShowPower = true;
    public bool CompareArmy;
    public float TextScale = 1.0f;
    public int HighlightArgb = unchecked((int)0xFFFFD700);
    public int UnitArgb = unchecked((int)0xFF8A9CFF);
    public int PowerArgb = unchecked((int)0xFFFFFFFF);
    public int WinArgb = unchecked((int)0xFF50C85A);
    public int LoseArgb = unchecked((int)0xFFDC4646);
    public bool OnHidden;
    public bool OnLocked = true;
    public bool OnUnlocked = true;
    public bool OnVisited;
    public List<string> Hide = [];
    public List<string> Highlight = [];
    public int Revision;

    public void Touch() => Revision++;
}
