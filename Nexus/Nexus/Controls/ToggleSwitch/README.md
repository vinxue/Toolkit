# ToggleSwitch Module

A copyable WPF module: a resource dictionary and a visual state manager. It styles
the standard `ToggleButton`; it does not add a control library, NuGet package,
configuration store, or dependency on the settings window.

## Requirements

- An SDK-style .NET 10 WPF application (`net10.0-windows`, `UseWPF=true`).
- WPF Fluent resources enabled before loading this dictionary, for example with
  `ThemeMode="System"` on the application's XAML root. Light and Dark also work.
- Keep the default SDK inclusion of `.cs` and `.xaml` files. The manager is compiled
  as C# and `ToggleSwitch.xaml` has the WPF `Page` build action automatically.

## Copy to Another Application

1. Copy this entire directory into the new application's `Controls/ToggleSwitch`.
2. Change the namespace in `ToggleSwitchVisualStateManager.cs` to `YourApp.Controls`.
3. Change `xmlns:controls` in `ToggleSwitch.xaml` to `clr-namespace:YourApp.Controls`.
4. Merge the dictionary in the consuming window or application. Replace `YourApp`
   in the URI below with the application's assembly name, which may differ from
   its namespace. No project reference or additional DLL is required.

```xml
<Window.Resources>
    <ResourceDictionary>
        <ResourceDictionary.MergedDictionaries>
            <ResourceDictionary Source="/YourApp;component/Controls/ToggleSwitch/ToggleSwitch.xaml" />
        </ResourceDictionary.MergedDictionaries>
        <!-- Other window resources go here. -->
    </ResourceDictionary>
</Window.Resources>
```

If the window already has a resource dictionary, add only the merged dictionary
entry. For application-wide use, use the same structure in `Application.Resources`.
Relative URIs work too: `Controls/ToggleSwitch/ToggleSwitch.xaml` for a root window,
or `../Controls/ToggleSwitch/ToggleSwitch.xaml` for a window in `Views`.

## Use

```xml
<ToggleButton Style="{StaticResource ToggleSwitchStyle}"
              IsChecked="{Binding IsFeatureEnabled, Mode=TwoWay}"
              AutomationProperties.Name="Enable feature" />
```

`IsChecked`, `IsEnabled`, `Click`, `Checked`, `Unchecked`, and `Command` retain normal
`ToggleButton` behavior. Use either binding or application-owned event handlers for
settings persistence. This module never reads or writes settings.

The template renders only the switch, not `Content`. Put labels and descriptions
beside it and supply an accessible name. It is a two-state switch with a 40 x 20 DIP
track inside a 40 x 32 DIP minimum hit target. Right/center alignment is the default;
override alignment on the instance for other layouts. Layout rounding is enabled.
The explicit style does not change ordinary buttons or other toggle buttons.

Light/dark colors and focus visuals come from WPF Fluent. Reduced-motion and
high-contrast settings follow Windows through bindings in the style. To override
them for tests, use the manager's `AnimationsEnabled` and `HighContrast` attached
properties; clear local values afterward to restore the bindings.

Use `IsEnabled="False"` for disabled feedback. Do not also dim the switch or its
parent with `Opacity`; the template already uses disabled brushes. Labels should
handle their own disabled foreground colors.

## Maintenance

Keep the dictionary and manager together. The track uses a complete fill with an
independent outline to avoid a light seam between a rounded border and its fill.
Preserve this structure when changing colors or interaction states.

PdfAir and Nexus keep separate copies. Synchronize changes to both copies; only
the CLR namespace should differ. Validate dictionary loading, two-way binding,
keyboard input, independent instances, light/dark and high-contrast states,
disabled feedback, and 100/125/150/200 percent DPI rendering after changes.

This is a Fluent-styled WPF switch, not a native WinUI control. Other WPF versions
or themes need an explicit resource-compatibility layer; missing theme brushes are
not supplied by this module.
