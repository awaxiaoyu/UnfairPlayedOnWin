using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace UnfairPlayedOnWin.App;

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

internal static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2; // Mica
    private const int DwmwcpRound = 2;
    private const int DwmwaWindowCornerPreference = 33;
    private static readonly Uri LightUri = new("pack://application:,,,/UnfairPlayedOnWin.App;component/Themes/Light.xaml", UriKind.Absolute);
    private static readonly Uri DarkUri = new("pack://application:,,,/UnfairPlayedOnWin.App;component/Themes/Dark.xaml", UriKind.Absolute);
    private static readonly Uri ControlsUri = new("pack://application:,,,/UnfairPlayedOnWin.App;component/Themes/FluentControls.xaml", UriKind.Absolute);

    public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.System;
    public static bool IsDark { get; private set; }

    public static event Action<bool>? ThemeChanged;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void Initialize(AppThemeMode mode)
    {
        CurrentMode = mode;
        var dark = ResolveIsDark(mode);
        ApplyThemeResources(dark);
    }

    public static void EnsureResourcesLoaded()
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
            return;

        var hasControls = resources.MergedDictionaries.Any(d =>
            d.Source?.OriginalString.EndsWith("Themes/FluentControls.xaml", StringComparison.OrdinalIgnoreCase) == true);

        if (!hasControls)
        {
            ApplyThemeResources(ResolveIsDark(CurrentMode));
            resources.MergedDictionaries.Add(new ResourceDictionary { Source = ControlsUri });
        }
    }
    public static AppThemeMode CycleMode(AppThemeMode mode) => mode switch
    {
        AppThemeMode.System => AppThemeMode.Dark,
        AppThemeMode.Dark => AppThemeMode.Light,
        _ => AppThemeMode.System
    };

    public static bool ResolveIsDark(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => IsSystemDarkMode()
    };

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int intValue && intValue == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyWindowChrome(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        try
        {
            var darkAttr = IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref darkAttr, sizeof(int));

            var corner = DwmwcpRound;
            _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));

            var backdrop = DwmsbtMainWindow;
            _ = DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows builds or headless test hosts.
        }
    }

    public static void SwitchTheme(AppThemeMode mode, Window? window = null, FrameworkElement? transitionHost = null, Point? origin = null)
    {
        CurrentMode = mode;
        var targetDark = ResolveIsDark(mode);
        if (targetDark == IsDark)
        {
            ThemeChanged?.Invoke(IsDark);
            return;
        }

        if (window is not null && transitionHost is Panel overlayHost && window.IsVisible && window.ActualWidth > 0 && window.ActualHeight > 0)
        {
            var width = (int)Math.Ceiling(window.ActualWidth);
            var height = (int)Math.Ceiling(window.ActualHeight);
            try
            {
                var dpi = VisualTreeHelper.GetDpi(window);
                var rtb = new RenderTargetBitmap(
                    Math.Max(1, (int)(width * dpi.DpiScaleX)),
                    Math.Max(1, (int)(height * dpi.DpiScaleY)),
                    dpi.PixelsPerInchX,
                    dpi.PixelsPerInchY,
                    PixelFormats.Pbgra32);

                if (window.Content is Visual rootVisual)
                {
                    rtb.Render(rootVisual);
                    rtb.Freeze();
                }

                ApplyThemeResources(targetDark);
                ApplyWindowChrome(window);

                var center = origin ?? new Point(width - 48, 28);
                var maxRadius = Math.Sqrt(
                    Math.Max(center.X, width - center.X) * Math.Max(center.X, width - center.X) +
                    Math.Max(center.Y, height - center.Y) * Math.Max(center.Y, height - center.Y)) + 24;

                var snapshotImage = new Image
                {
                    Source = rtb,
                    Stretch = Stretch.None,
                    IsHitTestVisible = false,
                    SnapsToDevicePixels = true
                };

                var fullRect = new RectangleGeometry(new Rect(0, 0, width, height));
                var revealHole = new EllipseGeometry(center, 0, 0);
                var inverseClip = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, revealHole);
                snapshotImage.Clip = inverseClip;

                overlayHost.Children.Add(snapshotImage);

                var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
                var duration = TimeSpan.FromMilliseconds(460);

                var rxAnim = new DoubleAnimation(0, maxRadius, duration) { EasingFunction = ease };
                var ryAnim = new DoubleAnimation(0, maxRadius, duration) { EasingFunction = ease };
                var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
                {
                    BeginTime = TimeSpan.FromMilliseconds(320),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };

                rxAnim.Completed += (_, _) => overlayHost.Children.Remove(snapshotImage);

                revealHole.BeginAnimation(EllipseGeometry.RadiusXProperty, rxAnim);
                revealHole.BeginAnimation(EllipseGeometry.RadiusYProperty, ryAnim);
                snapshotImage.BeginAnimation(UIElement.OpacityProperty, fadeOut);
                return;
            }
            catch
            {
                // Fallback to direct switch if off-screen or non-renderable.
            }
        }

        ApplyThemeResources(targetDark);
        if (window is not null)
            ApplyWindowChrome(window);
    }

    private static void ApplyThemeResources(bool dark)
    {
        IsDark = dark;
        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            var merged = resources.MergedDictionaries;
            for (var i = merged.Count - 1; i >= 0; i--)
            {
                var source = merged[i].Source?.OriginalString;
                if (source is not null && (source.EndsWith("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase) ||
                                           source.EndsWith("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    merged.RemoveAt(i);
                }
            }

            var themeDict = new ResourceDictionary { Source = dark ? DarkUri : LightUri };
            merged.Insert(0, themeDict);
        }

        ThemeChanged?.Invoke(IsDark);
    }
}
