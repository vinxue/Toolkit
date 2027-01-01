using System.Windows;

namespace PdfAir.Controls;

public sealed class ToggleSwitchVisualStateManager : VisualStateManager
{
    public static readonly DependencyProperty AnimationsEnabledProperty = DependencyProperty.RegisterAttached(
        "AnimationsEnabled", typeof(bool), typeof(ToggleSwitchVisualStateManager), new PropertyMetadata(true));

    public static readonly DependencyProperty HighContrastProperty = DependencyProperty.RegisterAttached(
        "HighContrast", typeof(bool), typeof(ToggleSwitchVisualStateManager), new PropertyMetadata(false));

    public static bool GetAnimationsEnabled(DependencyObject element) => (bool)element.GetValue(AnimationsEnabledProperty);
    public static void SetAnimationsEnabled(DependencyObject element, bool value) => element.SetValue(AnimationsEnabledProperty, value);
    public static bool GetHighContrast(DependencyObject element) => (bool)element.GetValue(HighContrastProperty);
    public static void SetHighContrast(DependencyObject element, bool value) => element.SetValue(HighContrastProperty, value);

    internal static bool ShouldAnimate(bool requested, bool loaded, bool enabled, bool highContrast) =>
        requested && loaded && enabled && !highContrast;

    protected override bool GoToStateCore(FrameworkElement control, FrameworkElement templateRoot, string stateName,
        VisualStateGroup group, VisualState state, bool useTransitions)
    {
        if (control == null || group == null || state == null) return false;
        return base.GoToStateCore(control, templateRoot, stateName, group, state,
            ShouldAnimate(useTransitions, control.IsLoaded, GetAnimationsEnabled(control), GetHighContrast(control)));
    }
}
