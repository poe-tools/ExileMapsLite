namespace ExileMapsLite;

public enum MarkerMode { Off, Nearest, All }

public enum MarkerShape { Circle, Square, Diamond }

public class ExpeditionSettings
{
    public bool Enabled;
    public MarkerMode Mode = MarkerMode.Nearest;
    public MarkerShape Shape = MarkerShape.Circle;
    public float MarkerSize = 11f;
    public float OutlineWidth = 2f;
    public float FillOpacity = 0.86f;
    public int OutlineArgb = unchecked((int)0xFFFFFFFF);
    public bool ShowLetter = true;
    public int LetterArgb = unchecked((int)0xFF141414);
    public bool ColorByWeight = true;
    public int HighlightArgb = unchecked((int)0xDC5AC8FF);
    public Dictionary<string, float> Weights = [];
    public int Revision;

    public void Touch() => Revision++;
}
