using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Editing;

namespace RivalsUIEditor.App.Controls;

/// <summary>Whether a value is keyed, by shape as well as color: a diamond has keys and is filled when one is at the playhead, a filled circle is changed but not keyed.</summary>
public sealed class KeyframeDot : Control
{
    public static readonly StyledProperty<KeyframeDotState> StateProperty = AvaloniaProperty.Register<KeyframeDot, KeyframeDotState>(nameof(State));
    public KeyframeDotState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    static KeyframeDot()
    {
        AffectsRender<KeyframeDot>(StateProperty);
        WidthProperty.OverrideDefaultValue<KeyframeDot>(10);
        HeightProperty.OverrideDefaultValue<KeyframeDot>(10);
    }

    public override void Render(DrawingContext context)
    {
        var brush = new SolidColorBrush(State switch
        {
            KeyframeDotState.Modified => Color.Parse("#F59E0B"),
            KeyframeDotState.KeyedAtTime => Color.Parse("#EF4444"),
            KeyframeDotState.KeyedElsewhere => Color.Parse("#22C55E"),
            _ => Color.FromUInt32((uint)ThemeColors.Neutral(0x89, 0x97, 0xAA))
        });
        bool diamond = State is KeyframeDotState.KeyedAtTime or KeyframeDotState.KeyedElsewhere;
        var fill = State is KeyframeDotState.KeyedAtTime or KeyframeDotState.Modified ? brush : null;
        var area = new Rect(Bounds.Size).Deflate(diamond ? 2 : 1.5);
        using (context.PushTransform(diamond ? Matrix.CreateTranslation(-area.Center) * Matrix.CreateRotation(Math.PI / 4) * Matrix.CreateTranslation(area.Center) : Matrix.Identity))
            context.DrawRectangle(fill, new Pen(brush, 1.4), area, diamond ? 0 : area.Width / 2, diamond ? 0 : area.Height / 2);
    }
}
