using System.Numerics;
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
    public CustomizationSettings Customization { get; set; } = new();
}

public partial class ExileMapsLite
{
    #region Tabs

    static readonly string[] TabNames = { "Nodes", "Connections", "Content", "Customization", "Names", "Cache", "Performance" };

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
                        if (TabNames[i] == "Customization") DrawCustomization();
                        else if (tabHolders.TryGetValue(TabNames[i], out var holder)) DrawHolders(holder.Children);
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

public partial class ExileMapsLite
{
    #region Reorder

    int dragFrom = -1;
    int dragTo = -1;

    void DragGrip(int index)
    {
        ImGui.Button(":::");
        if (ImGui.BeginDragDropSource())
        {
            dragFrom = index;
            ImGui.SetDragDropPayload("EMLLIST", IntPtr.Zero, 0);
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginDragDropTarget())
        {
            if (dragFrom >= 0) dragTo = index;
            ImGui.EndDragDropTarget();
        }
    }

    bool ApplyReorder<T>(List<T> list)
    {
        if (dragFrom < 0 || !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) return false;
        bool moved = false;
        if (dragTo >= 0 && dragFrom != dragTo && dragFrom < list.Count && dragTo < list.Count)
        {
            var item = list[dragFrom];
            list.RemoveAt(dragFrom);
            list.Insert(dragTo, item);
            moved = true;
        }
        dragFrom = dragTo = -1;
        return moved;
    }

    #endregion

    #region Customization

    readonly List<(string Key, string Label)> mapChoices = [];
    readonly HashSet<string> mapChoiceKeys = [];
    readonly Dictionary<string, string> mapLabels = [];
    readonly List<string> contentChoices = [];
    long choicesVersion = -1;
    string valueFilter = "";
    static readonly string[] StateNames = Enum.GetNames<NodeState>();

    void RefreshChoices()
    {
        long version = cache.Version;
        if (version == choicesVersion) return;
        choicesVersion = version;
        var st = cache.Static;
        mapChoices.Clear();
        mapChoiceKeys.Clear();
        mapLabels.Clear();
        for (int i = 0; i < st.Count && i < st.Name.Length; i++)
        {
            string name = st.Name[i];
            string id = i < st.MapId.Length ? st.MapId[i] : null;
            string key = string.IsNullOrEmpty(id) ? name : id;
            if (string.IsNullOrEmpty(key) || !mapChoiceKeys.Add(key)) continue;
            string label = string.IsNullOrEmpty(name) || name == key ? key : name;
            mapChoices.Add((key, label));
            mapLabels[key] = label;
        }
        mapChoices.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        contentChoices.Clear();
        var seen = new HashSet<string>();
        foreach (var kind in Enum.GetNames<ContentKind>())
            if (seen.Add(kind)) contentChoices.Add(kind);
        foreach (var id in ContentNames.ById)
            if (!string.IsNullOrEmpty(id) && seen.Add(id)) contentChoices.Add(id);
    }

    static Vector4 ToVec(int argb)
    {
        var c = System.Drawing.Color.FromArgb(argb);
        return new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
    }

    static int FromVec(Vector4 v) => System.Drawing.Color.FromArgb(
        (int)MathF.Round(v.W * 255f), (int)MathF.Round(v.X * 255f), (int)MathF.Round(v.Y * 255f), (int)MathF.Round(v.Z * 255f)).ToArgb();

    static string Title(StyleOverride o)
    {
        if (!string.IsNullOrEmpty(o.Label)) return o.Label;
        if (o.Conditions.Count == 0) return "All nodes";
        var parts = new List<string>();
        foreach (var c in o.Conditions)
            parts.Add(c.Values.Count == 0 ? c.Type.ToString() : string.Join("/", c.Values));
        return string.Join(" + ", parts);
    }

    void DrawCustomization()
    {
        RefreshChoices();
        var cs = Settings.Customization;
        var list = cs.Overrides;
        bool changed = false;
        if (ImGui.Button("+ Add override"))
        {
            list.Add(new StyleOverride());
            changed = true;
        }
        ImGui.SameLine();
        ImGui.TextDisabled("Applied top to bottom, a later override wins per field. Drag ::: to reorder.");

        int remove = -1;
        for (int i = 0; i < list.Count; i++)
        {
            var o = list[i];
            ImGui.PushID(i);
            DragGrip(i);
            ImGui.SameLine();
            ImGui.TextDisabled((i + 1).ToString("00"));
            ImGui.SameLine();
            if (ImGui.SmallButton("x")) remove = i;
            ImGui.SameLine();
            bool enabled = o.Enabled;
            if (ImGui.Checkbox("##enabled", ref enabled)) { o.Enabled = enabled; changed = true; }
            ImGui.SameLine();
            if (ImGui.TreeNodeEx(Title(o) + "###body", ImGuiTreeNodeFlags.None))
            {
                changed |= DrawOverrideBody(o);
                ImGui.TreePop();
            }
            ImGui.PopID();
        }

        if (remove >= 0 && remove < list.Count)
        {
            list.RemoveAt(remove);
            changed = true;
        }
        changed |= ApplyReorder(list);
        if (changed) cs.Touch();
    }

    bool DrawOverrideBody(StyleOverride o)
    {
        bool changed = false;
        string label = o.Label ?? "";
        ImGui.SetNextItemWidth(220f);
        if (ImGui.InputText("Label", ref label, 64)) { o.Label = label; changed = true; }

        int matchMode = o.MatchAny ? 1 : 0;
        ImGui.TextUnformatted("Applies when");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f);
        if (ImGui.Combo("##match", ref matchMode, "ALL conditions hold\0ANY condition holds\0\0"))
        {
            o.MatchAny = matchMode == 1;
            changed = true;
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(no conditions = every node)");
        int removeCond = -1;
        for (int c = 0; c < o.Conditions.Count; c++)
        {
            var cond = o.Conditions[c];
            ImGui.PushID(c);
            ImGui.SetNextItemWidth(110f);
            int type = (int)cond.Type;
            if (ImGui.Combo("##type", ref type, "Map\0Content\0State\0\0"))
            {
                cond.Type = (ConditionType)type;
                cond.Values.Clear();
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("remove")) removeCond = c;
            changed |= DrawValues(cond);
            ImGui.PopID();
        }
        if (removeCond >= 0)
        {
            o.Conditions.RemoveAt(removeCond);
            changed = true;
        }
        if (ImGui.SmallButton("+ condition"))
        {
            o.Conditions.Add(new StyleCondition());
            changed = true;
        }

        ImGui.Separator();
        changed |= VisibilityField("Node", o.NodeVisibility, v => o.NodeVisibility = v);
        changed |= VisibilityField("Label", o.LabelVisibility, v => o.LabelVisibility = v);
        bool set;
        set = o.SetNodeColor;
        if (ImGui.Checkbox("Node color", ref set)) { o.SetNodeColor = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetNodeColor);
        changed |= ColorField("##nodecolor", o.NodeColor, v => o.NodeColor = v);
        ImGui.EndDisabled();

        set = o.SetRadius;
        if (ImGui.Checkbox("Node radius", ref set)) { o.SetRadius = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetRadius);
        float radius = o.Radius;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("##radius", ref radius, 2f, 20f)) { o.Radius = radius; changed = true; }
        ImGui.EndDisabled();

        set = o.SetTextColor;
        if (ImGui.Checkbox("Text color", ref set)) { o.SetTextColor = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetTextColor);
        changed |= ColorField("##textcolor", o.TextColor, v => o.TextColor = v);
        ImGui.EndDisabled();

        set = o.SetTextScale;
        if (ImGui.Checkbox("Text scale", ref set)) { o.SetTextScale = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetTextScale);
        float scale = o.TextScale;
        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("##scale", ref scale, 0.5f, 2.5f))
        {
            o.TextScale = MathF.Round(scale * 4f) / 4f;
            changed = true;
        }
        ImGui.EndDisabled();

        set = o.SetOutline;
        if (ImGui.Checkbox("Text outline", ref set)) { o.SetOutline = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetOutline);
        bool on = o.Outline;
        if (ImGui.Checkbox("On##outline", ref on)) { o.Outline = on; changed = true; }
        ImGui.SameLine();
        changed |= ColorField("##outlinecolor", o.OutlineColor, v => o.OutlineColor = v);
        ImGui.EndDisabled();

        set = o.SetBackground;
        if (ImGui.Checkbox("Text background", ref set)) { o.SetBackground = set; changed = true; }
        ImGui.SameLine();
        ImGui.BeginDisabled(!o.SetBackground);
        on = o.Background;
        if (ImGui.Checkbox("On##background", ref on)) { o.Background = on; changed = true; }
        ImGui.SameLine();
        changed |= ColorField("##backgroundcolor", o.BackgroundColor, v => o.BackgroundColor = v);
        ImGui.EndDisabled();
        return changed;
    }

    static bool VisibilityField(string what, int value, Action<int> write)
    {
        ImGui.SetNextItemWidth(130f);
        if (!ImGui.Combo(what + "##vis" + what, ref value, "Inherit\0Show\0Hide\0\0")) return false;
        write(value);
        return true;
    }

    static bool ColorField(string id, int argb, Action<int> write)
    {
        var v = ToVec(argb);
        ImGui.SetNextItemWidth(160f);
        if (!ImGui.ColorEdit4(id, ref v, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar)) return false;
        write(FromVec(v));
        return true;
    }

    string ValueLabel(StyleCondition cond, string value) =>
        cond.Type == ConditionType.Map && mapLabels.TryGetValue(value, out var l) ? l : value;

    bool DrawValues(StyleCondition cond)
    {
        bool changed = false;
        int removeValue = -1;
        for (int v = 0; v < cond.Values.Count; v++)
        {
            ImGui.PushID(v);
            if (v > 0) ImGui.SameLine();
            if (ImGui.SmallButton(ValueLabel(cond, cond.Values[v]) + " x")) removeValue = v;
            ImGui.PopID();
        }
        if (removeValue >= 0)
        {
            cond.Values.RemoveAt(removeValue);
            changed = true;
        }

        ImGui.SetNextItemWidth(260f);
        if (!ImGui.BeginCombo("##add", "+ add value...")) return changed;
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##filter", "filter...", ref valueFilter, 64);
        string add = null;
        if (cond.Type == ConditionType.Map)
        {
            foreach (var (key, name) in mapChoices)
                if (Candidate(cond, key, name) && ImGui.Selectable(name + "##" + key)) add = key;
        }
        else if (cond.Type == ConditionType.Content)
        {
            foreach (var id in contentChoices)
                if (Candidate(cond, id, id) && ImGui.Selectable(id + "##" + id)) add = id;
        }
        else
        {
            foreach (var name in StateNames)
                if (Candidate(cond, name, name) && ImGui.Selectable(name + "##" + name)) add = name;
        }
        ImGui.EndCombo();
        if (add == null) return changed;
        cond.Values.Add(add);
        return true;
    }

    bool Candidate(StyleCondition cond, string key, string label) =>
        !cond.Values.Contains(key) && (valueFilter.Length == 0 || label.Contains(valueFilter, StringComparison.OrdinalIgnoreCase));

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

#region Overrides

public enum ConditionType { Map, Content, State }

public class StyleCondition
{
    public ConditionType Type { get; set; } = ConditionType.Map;
    public List<string> Values { get; set; } = [];
}

public class StyleOverride
{
    public bool Enabled { get; set; } = true;
    public string Label { get; set; } = "";
    public List<StyleCondition> Conditions { get; set; } = [];
    public bool MatchAny { get; set; }
    public int NodeVisibility { get; set; }
    public int LabelVisibility { get; set; }
    public bool SetNodeColor { get; set; }
    public int NodeColor { get; set; } = unchecked((int)0xFFFF8000);
    public bool SetRadius { get; set; }
    public float Radius { get; set; } = 6f;
    public bool SetTextColor { get; set; }
    public int TextColor { get; set; } = unchecked((int)0xFFFFFFFF);
    public bool SetTextScale { get; set; }
    public float TextScale { get; set; } = 1f;
    public bool SetOutline { get; set; }
    public bool Outline { get; set; } = true;
    public int OutlineColor { get; set; } = unchecked((int)0xFF000000);
    public bool SetBackground { get; set; }
    public bool Background { get; set; }
    public int BackgroundColor { get; set; } = unchecked((int)0xB4000000);
}

public class CustomizationSettings
{
    public List<StyleOverride> Overrides { get; set; } = [];
    public int Revision { get; set; }
    public void Touch() => Revision++;
}

#endregion
