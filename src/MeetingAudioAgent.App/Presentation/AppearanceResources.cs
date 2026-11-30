using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SystemColors = System.Windows.SystemColors;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Adapts presentation resources to the current Windows preferences.</summary>
public static class AppearanceResources
{
    private static bool _initialized;
    private static bool? _highContrastOverride;
    private static bool? _motionOverride;
    private static Dictionary<string, System.Windows.Media.Brush>? _normalPalette;
    private static Dictionary<System.Windows.Media.Color, SolidColorBrush>? _darkPalette;
    private static bool _dark;
    private static bool? _testDark;
    internal static bool DarkCaption => IsHighContrastActive ? SystemColors.WindowColor.R < 128 : _dark;
    internal static bool DarkTaskbar { get; private set; }
    internal static event Action? Changed;

    internal static System.Drawing.Color WebBackground => IsHighContrastActive
        ? System.Drawing.Color.FromArgb(SystemColors.WindowColor.R, SystemColors.WindowColor.G, SystemColors.WindowColor.B)
        : _dark ? System.Drawing.Color.FromArgb(24, 28, 35) : System.Drawing.Color.White;

    public static void Initialize()
    {
        if (System.Windows.Application.Current is not { } application) return;
        application.Dispatcher.VerifyAccess();
        if (!_initialized)
        {
            _normalPalette = BrushKeys.ToDictionary(key => key,
                key => application.TryFindResource(key) as System.Windows.Media.Brush
                    ?? throw new InvalidOperationException($"Missing appearance brush: {key}"));
            var tokens = application.Resources.MergedDictionaries[0];
            _darkPalette = tokens.Keys.OfType<string>().Where(key => key.StartsWith("Dark.", StringComparison.Ordinal))
                .ToDictionary(key => (System.Windows.Media.Color)tokens["Color." + key[5..]], key =>
                {
                    var brush = new SolidColorBrush((System.Windows.Media.Color)tokens[key]);
                    brush.Freeze();
                    return brush;
                });
            _initialized = true;
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            application.Exit += OnExit;
        }
        Apply();
    }

    internal static bool IsHighContrastActive => _highContrastOverride ?? SystemParameters.HighContrast;
    internal static IDisposable OverrideDarkForTesting(bool enabled)
    {
        var previous = _testDark;
        _testDark = enabled;
        Apply();
        return new RestoreOverride(() => _testDark = previous);
    }

    // Process-local smoke-check hooks: they never change Windows or user files.
    internal static IDisposable OverrideHighContrastForTesting(bool enabled)
    {
        Initialize();
        var previous = _highContrastOverride;
        _highContrastOverride = enabled;
        Apply();
        return new RestoreOverride(() => _highContrastOverride = previous);
    }

    internal static IDisposable OverrideMotionForTesting(bool enabled)
    {
        Initialize();
        var previous = _motionOverride;
        _motionOverride = enabled;
        Apply();
        return new RestoreOverride(() => _motionOverride = previous);
    }

    private static void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation) || IsHighContrastActive)
            ScheduleApply();
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.General)
            ScheduleApply();
    }

    private static void ScheduleApply()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke((Action)Apply);
    }

    private static void Apply()
    {
        if (System.Windows.Application.Current is not { } application) return;
        application.Dispatcher.VerifyAccess();
        var resources = application.Resources;
        var highContrast = IsHighContrastActive;
        if (_normalPalette is null) return;
        _dark = _testDark ?? (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0);
        DarkTaskbar = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is not 1;
        foreach (var (key, brush) in _normalPalette)
            resources[key] = highContrast ? HighContrastBrush(key) : _dark && key is not ("Brush.Text.OnAccent" or "Brush.Button.Primary.Hover")
                && brush is SolidColorBrush solid && _darkPalette!.TryGetValue(solid.Color, out var dark) ? dark : brush;
        resources["Overlay.Shadow.Color"] = highContrast ? Colors.Transparent : resources[_dark ? "Dark.Shadow" : "Color.Shadow"];
        resources["Appearance.IsHighContrast"] = highContrast;
        resources["Motion.Enabled"] = _motionOverride ?? SystemParameters.ClientAreaAnimation;
        Changed?.Invoke();
    }

    private static System.Windows.Media.Brush HighContrastBrush(string key) => key switch
    {
        "Brush.Accent" or "Brush.Accent.Pressed" or "Brush.Button.Primary" or "Brush.Button.Primary.Hover" or
        "Brush.Selection.Background" or "Brush.Selection.Border" or "Brush.Focus" or "Accent" or
        "Brush.Shell.Accent" or "Brush.Shell.Selection" => SystemColors.HighlightBrush,
        "Brush.Text.OnAccent" or "Brush.Selection.Foreground" or "Brush.Focus.OnSelection" or
        "Brush.Shell.SelectionText" => SystemColors.HighlightTextBrush,
        "Brush.Link" => SystemColors.HotTrackBrush,
        "Brush.Disabled.Foreground" => SystemColors.GrayTextBrush,
        "Brush.Disabled.Background" or "Brush.Sidebar" or "Brush.Surface.Subtle" or "Brush.Surface.Hover" or
        "Brush.Surface.Pressed" or "Brush.Accent.Tint" or "Brush.Info.Background" or "Brush.Success.Background" or
        "Brush.Warning.Background" or "Brush.Danger.Background" or "Brush.Danger.Hover" or
        "Brush.Danger.Pressed" or "Brush.Shell.Sidebar" or "Brush.Shell.Toolbar" or "Brush.Shell.Fill" or
        "Brush.Shell.Hover" or "Brush.Shell.WarningBackground" => SystemColors.ControlBrush,
        "Brush.Background.Window" or "Brush.Surface" or "Brush.Shell.Canvas" or "Brush.Shell.Panel" => SystemColors.WindowBrush,
        "Brush.Info.Foreground" or "Brush.Success.Foreground" or "Brush.Warning.Foreground" or
        "Brush.Danger.Foreground" or "Brush.Shell.Warning" => SystemColors.ControlTextBrush,
        _ => SystemColors.WindowTextBrush
    };

    private static void OnExit(object sender, ExitEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (System.Windows.Application.Current is { } application) application.Exit -= OnExit;
        _initialized = false;
        _highContrastOverride = null;
        _motionOverride = null;
        _normalPalette = null;
        _darkPalette = null;
    }

    private sealed class RestoreOverride(Action restore) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            System.Windows.Application.Current?.Dispatcher.VerifyAccess();
            restore();
            Apply();
        }
    }

    private static readonly string[] BrushKeys =
    [
        "Brush.Background.Window", "Brush.Sidebar", "Brush.Surface", "Brush.Surface.Subtle", "Brush.Surface.Hover",
        "Brush.Surface.Pressed", "Brush.Border.Subtle", "Brush.Border.Control", "Brush.Text.Primary",
        "Brush.Text.Secondary", "Brush.Text.Tertiary", "Brush.Text.OnAccent", "Brush.Accent", "Brush.Accent.Pressed", "Brush.Accent.Tint",
        "Brush.Button.Primary", "Brush.Button.Primary.Hover", "Brush.Link", "Brush.Focus", "Brush.Focus.OnSelection", "Brush.Selection.Background",
        "Brush.Selection.Foreground", "Brush.Selection.Border", "Brush.Disabled.Background",
        "Brush.Disabled.Foreground", "Brush.Disabled.Border", "Brush.Info.Background", "Brush.Info.Foreground",
        "Brush.Success.Background", "Brush.Success.Foreground", "Brush.Warning.Background", "Brush.Warning.Foreground",
        "Brush.Success.Indicator", "Brush.Warning.Indicator", "Brush.Recording.Indicator",
        "Brush.Danger.Background", "Brush.Danger.Hover", "Brush.Danger.Pressed", "Brush.Danger.Foreground",
        "Brush.Shell.Canvas", "Brush.Shell.Sidebar", "Brush.Shell.Toolbar", "Brush.Shell.Panel", "Brush.Shell.Secondary",
        "Brush.Shell.Accent", "Brush.Shell.Selection", "Brush.Shell.SelectionText", "Brush.Shell.Separator",
        "Brush.Shell.Fill", "Brush.Shell.Hover", "Brush.Shell.Warning", "Brush.Shell.WarningBackground",
        "Ink", "Muted", "Accent"
    ];
}
