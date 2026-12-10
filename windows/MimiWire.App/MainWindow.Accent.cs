using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, SolidColorBrush> nativeAccentBrushes = [];

    private void InitializeNativeAccentResources()
    {
        Add(accent,
            "AccentFillColorDefaultBrush", "AccentFillColorSelectedTextBackgroundBrush", "AccentTextFillColorPrimaryBrush",
            "NavigationViewSelectionIndicatorForeground", "SliderTrackValueFill", "SliderThumbBackground",
            "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked",
            "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminate",
            "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "ComboBoxItemPillFillBrush",
            "RadioButtonOuterEllipseCheckedStroke", "RadioButtonOuterEllipseCheckedFill",
            "TextControlBorderBrushFocused", "TextControlSelectionHighlightColor", "ProgressRingForegroundThemeBrush",
            "AccentButtonBackground");
        Add(accentHover,
            "AccentFillColorSecondaryBrush", "AccentTextFillColorSecondaryBrush",
            "SliderTrackValueFillPointerOver", "SliderThumbBackgroundPointerOver",
            "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
            "CheckBoxCheckBackgroundFillIndeterminatePointerOver", "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver",
            "ToggleSwitchFillOnPointerOver", "ToggleSwitchStrokeOnPointerOver", "RadioButtonOuterEllipseCheckedStrokePointerOver",
            "RadioButtonOuterEllipseCheckedFillPointerOver", "AccentButtonBackgroundPointerOver");
        Add(accentPressed,
            "AccentFillColorTertiaryBrush", "AccentTextFillColorTertiaryBrush",
            "SliderTrackValueFillPressed", "SliderThumbBackgroundPressed",
            "CheckBoxCheckBackgroundFillCheckedPressed", "CheckBoxCheckBackgroundStrokeCheckedPressed",
            "CheckBoxCheckBackgroundFillIndeterminatePressed", "CheckBoxCheckBackgroundStrokeIndeterminatePressed",
            "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOnPressed", "RadioButtonOuterEllipseCheckedStrokePressed",
            "RadioButtonOuterEllipseCheckedFillPressed", "AccentButtonBackgroundPressed");
        Add(onAccent,
            "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush", "TextOnAccentFillColorSelectedTextBrush",
            "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver", "CheckBoxCheckGlyphForegroundCheckedPressed",
            "CheckBoxCheckGlyphForegroundIndeterminate", "CheckBoxCheckGlyphForegroundIndeterminatePointerOver", "CheckBoxCheckGlyphForegroundIndeterminatePressed",
            "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed",
            "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed");

        SetNativeAccentResources(Root.Resources);
        WithNativeAccent(Nav, "NavigationView");
        foreach (var item in Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>())
            WithNativeAccent(item, "NavigationView");

        void Add(SolidColorBrush brush, params string[] keys)
        {
            foreach (string key in keys) nativeAccentBrushes.Add(key, brush);
        }
    }

    private void SetNativeAccentResources(ResourceDictionary resources, string? prefix = null)
    {
        foreach (var (key, brush) in nativeAccentBrushes)
            if (prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                resources[key] = brush;
    }

    private T WithNativeAccent<T>(T control, string? prefix = null) where T : FrameworkElement
    {
        SetNativeAccentResources(control.Resources, prefix);
        return control;
    }
}
