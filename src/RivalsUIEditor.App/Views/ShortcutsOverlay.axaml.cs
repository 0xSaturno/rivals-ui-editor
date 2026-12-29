using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace RivalsUIEditor.App.Views;

public sealed record ShortcutItem(string Action, params string[] Keys);
public sealed record ShortcutGroup(string Title, params ShortcutItem[] Items);

/// <summary>F1 cheat sheet. Lists what <c>MainWindow.OnMainKeyDown</c> and the viewport/timeline controls handle.</summary>
public partial class ShortcutsOverlay : UserControl
{
    private IInputElement? _previousFocus;

    public ShortcutsOverlay()
    {
        InitializeComponent();

        LeftGroups.ItemsSource = new ShortcutGroup[]
        {
            new("General",
                new("Show or close this list", "F1"),
                new("Search all actions", "F3"),
                new("Save project", "Ctrl+S"),
                new("Save project as", "Ctrl+Shift+S"),
                new("Open the Export page", "Ctrl+E"),
                new("Undo", "Ctrl+Z"),
                new("Redo", "Ctrl+Y", "Ctrl+Shift+Z"),
                new("Switch Animate / Rig mode", "Ctrl+Tab"),
                new("Rename selected layer or bone", "F2")),
            new("Tools",
                new("Select", "Q"),
                new("Move", "V"),
                new("Rotate", "C"),
                new("Scale", "X"),
                new("Transform: move, rotate and scale in one", "B"),
                new("Shear", "Z"),
                new("Measure distance and angle", "T"),
                new("Edit mesh", "M"),
                new("Edit mesh: add a vertex (Rig mode)", "Ctrl+Click"),
                new("Edit mesh: move a vertex, picture stays (Rig mode)", "Drag"),
                new("Edit mesh: move a vertex along an edge (Rig mode)", "Shift+Drag"),
                new("Edit mesh: bend the picture, keys a deform (Animate mode)", "Drag"),
                new("Edit mesh: delete a vertex (Rig mode)", "Alt+Click"),
                new("Paint weights", "G"),
                new("Create bone", "N"),
                new("Auto-IK on / off", "I"),
                new("Nudge bone or image 10 px (Move or Transform tool)", "Arrows"),
                new("Nudge bone or image 1 px (Move or Transform tool)", "Shift+Arrows"),
                new("Reset bone to setup pose", "Ctrl+Shift+J")),
            new("View",
                new("Zoom to fit", "Ctrl+Shift+F"),
                new("Zoom to 100%", "Ctrl+F"),
                new("Hide or show the layer under the mouse", "H"),
                new("FPS and Triangle Counts", "Shift+F3"))
        };

        RightGroups.ItemsSource = new ShortcutGroup[]
        {
            new("Playback and keyframes",
                new("Play / pause", "Space"),
                new("Previous / next frame", "←", "→"),
                new("Set work area start / end", "[", "]"),
                new("Key all edited properties", "K"),
                new("Key the active tool's property", "L"),
                new("Copy / paste keyframes", "Ctrl+C", "Ctrl+V"),
                new("Select all keyframes (pointer over timeline)", "Ctrl+A"),
                new("Delete selected keyframes", "Delete"),
                new("Clear keyframe selection", "Esc"),
                new("Split clip", "Ctrl+K")),
            new("Rulers and measuring",
                new("Show or hide rulers and guides", "R"),
                new("Add a guide", "Drag off a ruler"),
                new("Remove a guide", "Drag back to ruler"),
                new("Type a guide's exact position", "Double-click"),
                new("Measure: snap to the box around a layer", "Hold Alt"),
                new("Measure: 45° steps", "Hold Shift"),
                new("Clear the measured line (any tool)", "Click its ×"),
                new("Move: snap to other images too (rulers on)", "Hold Alt"),
                new("Move or measure without snapping", "Hold Ctrl")),
            new("Mouse",
                new("Pan viewport or timeline", "Right-drag", "Middle-drag"),
                new("Zoom viewport", "Wheel"),
                new("Zoom timeline", "Ctrl+Wheel"),
                new("Box-select keyframes", "Ctrl+Drag"),
                new("Scrub between frames", "Shift+Drag"),
                new("Stretch clip speed", "Alt+Drag edge"),
                new("Number box: fine / coarse", "Shift+Drag", "Alt+Drag"))
        };
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            IsVisible = false;
            _previousFocus?.Focus();
            _previousFocus = null;
            return;
        }

        _previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        IsVisible = true;
        Focus();
    }

    /// <summary>Runs before any other key handler. While open, no shortcut reaches the editor behind it.</summary>
    public void HandlePreviewKey(KeyEventArgs e)
    {
        bool plain = e.KeyModifiers == KeyModifiers.None;
        if (plain && (e.Key == Key.F1 || (IsVisible && e.Key == Key.Escape)))
        {
            Toggle();
            e.Handled = true;
        }
        else if (IsVisible && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)) // Alt+F4 must still close the app
        {
            e.Handled = true;
        }
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e) => Toggle();
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Toggle();
}
