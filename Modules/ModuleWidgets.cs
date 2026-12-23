using System.Numerics;
using System.Windows.Forms;
using ExileCore2.Shared.Nodes;

namespace ExileMapsLite;

internal static class ModuleWidgets
{
    public sealed class TableColumn<T>
    {
        public string Header = "";
        public float Width;
        public bool DefaultSortDescending;
        public Func<T, IComparable> SortKey;
        public Action<T, int> Draw;
    }

    public static void CellText(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
    }

    public static Vector4 ArgbToVec(int argb)
    {
        var c = System.Drawing.Color.FromArgb(argb);
        return new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
    }

    public static int VecToArgb(Vector4 v) => System.Drawing.Color.FromArgb(
        (int)MathF.Round(Math.Clamp(v.W, 0f, 1f) * 255f),
        (int)MathF.Round(Math.Clamp(v.X, 0f, 1f) * 255f),
        (int)MathF.Round(Math.Clamp(v.Y, 0f, 1f) * 255f),
        (int)MathF.Round(Math.Clamp(v.Z, 0f, 1f) * 255f)).ToArgb();

    public static void Hotkey(string label, string id, HotkeyNodeV2 node)
    {
        var v = node.Value;
        var face = v.Key != Keys.None ? (v.Win ? "Win+" : "") + v.Key : v.ControllerKey.ToString();
        node.DrawPickerButton($"{face}##hk_{id}");
        ImGui.SameLine();
        ImGui.TextUnformatted(label);
    }

    public static void TabBar(string id, params (string Label, Action Body)[] tabs)
    {
        if (!ImGui.BeginTabBar("##" + id))
            return;
        try
        {
            foreach (var (label, body) in tabs)
            {
                if (!ImGui.BeginTabItem(label))
                    continue;
                try { body(); }
                finally { ImGui.EndTabItem(); }
            }
        }
        finally { ImGui.EndTabBar(); }
    }

    public static void DrawTable<T>(string id, List<T> items, TableColumn<T>[] columns, ref string filter, Func<T, string> filterText, float height)
    {
        ImGui.PushID(id);
        if (filterText != null)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##filter", "Search...", ref filter, 128);
        }

        var available = ImGui.GetContentRegionAvail().Y;
        if (available > 0)
            height = MathF.Min(height, available);

        var visible = new List<int>();
        for (var i = 0; i < items.Count; i++)
            if (filterText == null || string.IsNullOrWhiteSpace(filter) || filterText(items[i]).Contains(filter, StringComparison.OrdinalIgnoreCase))
                visible.Add(i);

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.ScrollY;
        if (ImGui.BeginTable("t", columns.Length, flags, new Vector2(0, height)))
        {
            foreach (var column in columns)
            {
                var columnFlags = (column.Width > 0 ? ImGuiTableColumnFlags.WidthFixed : ImGuiTableColumnFlags.WidthStretch) | (column.SortKey == null ? ImGuiTableColumnFlags.NoSort : ImGuiTableColumnFlags.None);
                if (column.DefaultSortDescending)
                    columnFlags |= ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending;
                ImGui.TableSetupColumn(column.Header, columnFlags, column.Width);
            }

            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();

            var specs = ImGui.TableGetSortSpecs();
            if (specs.SpecsCount > 0)
                SortRows(visible, items, columns[specs.Specs.ColumnIndex].SortKey, specs.Specs.SortDirection == ImGuiSortDirection.Ascending);

            var clipper = ImGui.ImGuiListClipper();
            clipper.Begin(visible.Count);
            while (clipper.Step())
                for (var k = clipper.DisplayStart; k < clipper.DisplayEnd; k++)
                    DrawRow(items[visible[k]], visible[k], columns);
            clipper.End();
            clipper.Destroy();
            ImGui.EndTable();
        }

        ImGui.PopID();
    }

    static void SortRows<T>(List<int> order, List<T> items, Func<T, IComparable> key, bool ascending)
    {
        if (key == null)
            return;
        order.Sort((a, b) =>
        {
            var compared = Comparer<IComparable>.Default.Compare(key(items[a]), key(items[b]));
            return compared == 0 ? a.CompareTo(b) : ascending ? compared : -compared;
        });
    }

    static void DrawRow<T>(T item, int index, TableColumn<T>[] columns)
    {
        ImGui.PushID(index);
        ImGui.TableNextRow();
        for (var column = 0; column < columns.Length; column++)
        {
            ImGui.TableNextColumn();
            ImGui.PushID(column);
            columns[column].Draw(item, index);
            ImGui.PopID();
        }

        ImGui.PopID();
    }
}
