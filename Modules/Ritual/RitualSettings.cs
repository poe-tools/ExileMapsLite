using System.Numerics;
using GameOffsets2.Native;

namespace ExileMapsLite;

public class RitualModDef
{
    public string id;
    public string text;
    public string item;
    public int count;
}

public class StartRow
{
    public Vector2i Start;
    public int Id = -1;
    public string Name = "";
    public float Weight;
    public float Value;
    public int Maps;
    public int Visible;
}

public class RitualSettings
{
    public bool Enabled;
    public bool ShowForetellings, RoutePlanner, UnlockedOnly, DebugRolls;
    public int PlanSteps = 6;
    public bool LogScale = true;
    public Vector2 PanelPos = new(20f, 180f);
    public Dictionary<string, float> Weights = [];
}
