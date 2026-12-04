using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using PreviewLimit.Housing;
using System;
using System.Numerics;

namespace PreviewLimit.UI;

/// <summary>Main window: list of pinned previews, switch between them (the vanilla controls then move them) or remove them.</summary>
public sealed class PinListWindow : Window, IDisposable
{
    private static readonly Vector4 SelectedColor = new(1f, 0.8f, 0.2f, 1f);
    private static readonly Vector4 OtherColor = new(1f, 1f, 1f, 0.6f);

    private readonly PreviewPinner pinner;
    private readonly DyePalette dyes = new();

    // Set when an item was selected for the vanilla controls: the game only gets the mouse and keyboard
    // once no plugin window has focus.
    private volatile bool releaseFocus;
    private int selected = -1;

    public PinListWindow(PreviewPinner pinner)
        : base("PreviewLimit")
    {
        this.pinner = pinner;

        Size = new Vector2(320, 380);
        SizeCondition = ImGuiCond.FirstUseEver;

        pinner.ItemSelected += _ => releaseFocus = true;

        // Select each new pin so it can be adjusted right away.
        pinner.PinAdded += pin =>
        {
            for (var i = 0; i < pinner.Pins.Count; i++)
            {
                if (pinner.Pins[i] == pin)
                    selected = i;
            }
        };
    }

    public void Dispose() { }

    // Rows the list shows at least; the window can't be made smaller than that.
    private const int MinListRows = 4;

    private static float RowHeight => ImGui.GetFrameHeightWithSpacing();

    public override void PreDraw()
    {
        var style = ImGui.GetStyle();
        var listHeight = MinListRows * RowHeight + 2 * style.WindowPadding.Y;
        var height = ImGui.GetFrameHeight() + 2 * style.WindowPadding.Y + 2 * RowHeight + listHeight;

        // Dalamud scales the constraints itself.
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(260, height / ImGuiHelpers.GlobalScale),
            MaximumSize = new Vector2(float.MaxValue),
        };
    }

    public override void Draw()
    {
        var pins = pinner.Pins;
        if (selected >= pins.Count)
            selected = pins.Count - 1;

        DrawToolbar();

        if (pins.Count == 0)
            return;

        DrawList();

        // The row buttons can remove an entry right away (same frame), so check the selection again.
        if (selected >= pins.Count)
            selected = pins.Count - 1;

        DrawWorldMarkers();

        if (releaseFocus)
        {
            releaseFocus = false;
            ImGui.SetWindowFocus((string?)null);
        }
    }

    private void DrawToolbar()
    {
        var autoPin = pinner.AutoPin;
        if (ImGui.Checkbox("Auto-pin", ref autoPin))
            pinner.AutoPin = autoPin;

        ImGui.SameLine();
        ImGui.BeginDisabled(pinner.Resetting);
        if (ImGui.Button(pinner.Resetting ? "Resetting..." : "Reset previews"))
        {
            pinner.ResetPreviews();
            selected = -1;
        }

        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Removes every preview, including stray copies left in the room.");
    }

    private void DrawList()
    {
        var pins = pinner.Pins;

        ImGui.BeginDisabled(pins.Count < 2);
        if (ImGui.ArrowButton("##prev", ImGuiDir.Left))
            Select(selected <= 0 ? pins.Count - 1 : selected - 1);

        ImGui.SameLine();
        if (ImGui.ArrowButton("##next", ImGuiDir.Right))
            Select((selected + 1) % pins.Count);

        ImGui.EndDisabled();

        // The list fills the rest of the window.
        using var child = ImRaii.Child("pins", Vector2.Zero, true);
        if (!child)
            return;

        var style = ImGui.GetStyle();
        var buttonWidth = ImGui.GetFrameHeight();
        var disabledText = style.Colors[(int)ImGuiCol.TextDisabled];

        for (var i = 0; i < pins.Count; i++)
        {
            var pin = pins[i];
            // Dye and trash on every row, pin only on unpinned ones; the name gets the rest.
            var buttons = pin.Keep ? 2 : 3;
            var labelWidth = ImGui.GetContentRegionAvail().X - buttons * (buttonWidth + style.ItemSpacing.X);

            // Unpinned entries are dimmed: they go away when the preview window closes.
            using (ImRaii.PushColor(ImGuiCol.Text, disabledText, !pin.Keep))
            {
                if (ImGui.Selectable($"{pin.Name}##pin{i}", i == selected, ImGuiSelectableFlags.None, new Vector2(labelWidth, 0)))
                    Select(i);
            }

            ImGui.SameLine();
            DrawDyeButton(pin, i);

            // Pin button only for unpinned entries; a pinned entry that isn't wanted is just deleted.
            if (!pin.Keep)
            {
                ImGui.SameLine();
                if (ImGuiComponents.IconButton($"##keep{i}", FontAwesomeIcon.Thumbtack))
                    pinner.SetPinned(pin, true);
            }

            ImGui.SameLine();
            if (ImGuiComponents.IconButton($"##delete{i}", FontAwesomeIcon.TrashAlt))
                pinner.Remove(pin);
        }
    }

    /// <summary>
    /// Dye button for a row, tinted with its current dye; greyed out when the item can't be dyed.
    /// Opens the dye palette for that item, so it can be dyed without selecting it first.
    /// </summary>
    private void DrawDyeButton(PreviewPinner.Pin pin, int index)
    {
        var canDye = PreviewPinner.CanDye(pin);
        var current = canDye ? PreviewPinner.ReadStain(pin) : (byte)0;
        DyePalette.Dye dye = default;
        var tinted = canDye && dyes.TryGet(current, out dye);

        using (ImRaii.Disabled(!canDye))
        using (ImRaii.PushColor(ImGuiCol.Text, dye.Color, tinted))
        {
            if (ImGuiComponents.IconButton($"##dye{index}", FontAwesomeIcon.PaintBrush))
                ImGui.OpenPopup($"dyes{index}");
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!canDye ? "Can't be dyed" : tinted ? dye.Name : "Dye");

        using var popup = ImRaii.Popup($"dyes{index}");
        if (!popup)
            return;

        if (dyes.Draw(current, out var picked))
        {
            pinner.SetStain(pin, picked);
            ImGui.CloseCurrentPopup();
        }
    }

    private void Select(int index)
    {
        selected = index;

        // Hand the pin to the game's own move/rotate controls.
        pinner.Activate(pinner.Pins[index]);
    }

    /// <summary>Marks pins in the game world; the selected one is highlighted and labelled.</summary>
    private void DrawWorldMarkers()
    {
        var drawList = ImGui.GetForegroundDrawList();
        var pins = pinner.Pins;

        for (var i = 0; i < pins.Count; i++)
        {
            var pin = pins[i];
            if (!PreviewPinner.IsAlive(pin))
                continue;

            if (!Plugin.GameGui.WorldToScreen(PreviewPinner.ReadPosition(pin), out var screen))
                continue;

            var isSelected = i == selected;
            var color = ImGui.GetColorU32(isSelected ? SelectedColor : OtherColor);

            drawList.AddCircleFilled(screen, isSelected ? 6f : 3f, color);
            if (isSelected)
                drawList.AddCircle(screen, 12f, color, 0, 2f);
        }
    }
}
