using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace UnfairPlayedOnWin.App;

/// <summary>
/// Fluent motion primitives: pointer spotlight reveal, spring press/hover feedback,
/// staggered entrance animations, smooth animated tab/drawer transitions, and pulsing telemetry.
/// </summary>
public static class FluentMotion
{
    private static readonly IEasingFunction FluentDecelerate = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction FluentSpring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 };
    private static readonly IEasingFunction FluentStandard = new QuarticEase { EasingMode = EasingMode.EaseOut };

    #region Reveal Spotlight (Fluent Pointer Glow)

    public static readonly DependencyProperty EnableSpotlightProperty =
        DependencyProperty.RegisterAttached(
            "EnableSpotlight",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnEnableSpotlightChanged));

    public static bool GetEnableSpotlight(DependencyObject obj) => (bool)obj.GetValue(EnableSpotlightProperty);
    public static void SetEnableSpotlight(DependencyObject obj, bool value) => obj.SetValue(EnableSpotlightProperty, value);

    public static readonly DependencyProperty SpotlightBrushProperty =
        DependencyProperty.RegisterAttached(
            "SpotlightBrush",
            typeof(Brush),
            typeof(FluentMotion),
            new PropertyMetadata(null));

    public static Brush? GetSpotlightBrush(DependencyObject obj) => (Brush?)obj.GetValue(SpotlightBrushProperty);
    public static void SetSpotlightBrush(DependencyObject obj, Brush? value) => obj.SetValue(SpotlightBrushProperty, value);

    private static void OnEnableSpotlightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        if ((bool)e.NewValue)
        {
            element.MouseMove += OnSpotlightMouseMove;
            element.MouseLeave += OnSpotlightMouseLeave;
            element.MouseEnter += OnSpotlightMouseEnter;
        }
        else
        {
            element.MouseMove -= OnSpotlightMouseMove;
            element.MouseLeave -= OnSpotlightMouseLeave;
            element.MouseEnter -= OnSpotlightMouseEnter;
        }
    }

    private static RadialGradientBrush EnsureSpotlightBrush(UIElement element)
    {
        if (GetSpotlightBrush(element) is RadialGradientBrush existing)
            return existing;

        var color = TryResolveColor("RevealSpotlightColor", Color.FromArgb(36, 45, 212, 167));
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.55,
            RadiusY = 0.75,
            Opacity = 0,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientStops =
            [
                new GradientStop(color, 0.0),
                new GradientStop(Color.FromArgb((byte)(color.A / 2), color.R, color.G, color.B), 0.45),
                new GradientStop(Colors.Transparent, 1.0)
            ]
        };
        SetSpotlightBrush(element, brush);
        return brush;
    }

    private static void OnSpotlightMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element)
            return;

        var brush = EnsureSpotlightBrush(element);
        var color = TryResolveColor("RevealSpotlightColor", Color.FromArgb(36, 45, 212, 167));
        brush.GradientStops[0].Color = color;
        brush.GradientStops[1].Color = Color.FromArgb((byte)(color.A / 2), color.R, color.G, color.B);
        brush.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = FluentDecelerate
        });
    }

    private static void OnSpotlightMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return;

        var brush = EnsureSpotlightBrush(element);
        var pos = e.GetPosition(element);
        var rx = Math.Clamp(pos.X / element.ActualWidth, 0, 1);
        var ry = Math.Clamp(pos.Y / element.ActualHeight, 0, 1);
        var rel = new Point(rx, ry);
        brush.Center = rel;
        brush.GradientOrigin = rel;
    }

    private static void OnSpotlightMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element)
            return;

        var brush = EnsureSpotlightBrush(element);
        brush.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = FluentDecelerate
        });
    }

    #endregion

    #region Spring Press & Tactile Micro-Interaction

    public static readonly DependencyProperty EnableSpringPressProperty =
        DependencyProperty.RegisterAttached(
            "EnableSpringPress",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnEnableSpringPressChanged));

    public static bool GetEnableSpringPress(DependencyObject obj) => (bool)obj.GetValue(EnableSpringPressProperty);
    public static void SetEnableSpringPress(DependencyObject obj, bool value) => obj.SetValue(EnableSpringPressProperty, value);

    private static void OnEnableSpringPressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;

        if ((bool)e.NewValue)
        {
            element.PreviewMouseLeftButtonDown += OnSpringDown;
            element.PreviewMouseLeftButtonUp += OnSpringUp;
            element.MouseLeave += OnSpringLeave;
        }
        else
        {
            element.PreviewMouseLeftButtonDown -= OnSpringDown;
            element.PreviewMouseLeftButtonUp -= OnSpringUp;
            element.MouseLeave -= OnSpringLeave;
        }
    }

    private static ScaleTransform EnsureScaleTransform(UIElement element)
    {
        if (element is FrameworkElement fe)
            fe.RenderTransformOrigin = new Point(0.5, 0.5);

        if (element.RenderTransform is ScaleTransform scale)
            return scale;

        if (element.RenderTransform is TransformGroup group)
        {
            var existing = group.Children.OfType<ScaleTransform>().FirstOrDefault();
            if (existing is not null)
                return existing;
            var added = new ScaleTransform(1, 1);
            group.Children.Add(added);
            return added;
        }

        var created = new ScaleTransform(1, 1);
        element.RenderTransform = created;
        return created;
    }

    private static void OnSpringDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled)
            return;

        var scale = EnsureScaleTransform(element);
        var anim = new DoubleAnimation(0.965, TimeSpan.FromMilliseconds(95))
        {
            EasingFunction = FluentDecelerate
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static void OnSpringUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element)
            return;
        ReleaseSpring(element);
    }

    private static void OnSpringLeave(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element)
            return;
        ReleaseSpring(element);
    }

    private static void ReleaseSpring(UIElement element)
    {
        var scale = EnsureScaleTransform(element);
        var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = FluentSpring
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    #endregion

    #region Staggered Entrance & Page Transitions

    public static readonly DependencyProperty EntranceDelayProperty =
        DependencyProperty.RegisterAttached(
            "EntranceDelay",
            typeof(int),
            typeof(FluentMotion),
            new PropertyMetadata(-1, OnEntranceDelayChanged));

    public static int GetEntranceDelay(DependencyObject obj) => (int)obj.GetValue(EntranceDelayProperty);
    public static void SetEntranceDelay(DependencyObject obj, int value) => obj.SetValue(EntranceDelayProperty, value);

    private static void OnEntranceDelayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe)
            return;

        if ((int)e.NewValue >= 0)
            fe.Loaded += OnEntranceLoaded;
        else
            fe.Loaded -= OnEntranceLoaded;
    }

    private static void OnEntranceLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe)
            return;
        fe.Loaded -= OnEntranceLoaded;
        AnimateEntrance(fe, GetEntranceDelay(fe), 18);
    }

    public static void AnimateEntrance(FrameworkElement element, int delayMs = 0, double offsetY = 14)
    {
        var translate = EnsureTranslateTransform(element);
        element.Opacity = 0.25;
        translate.Y = offsetY;

        var begin = TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
        var fade = new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(260))
        {
            BeginTime = begin,
            EasingFunction = FluentDecelerate
        };
        var slide = new DoubleAnimation(offsetY, 0, TimeSpan.FromMilliseconds(320))
        {
            BeginTime = begin,
            EasingFunction = FluentStandard
        };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    public static void AnimatePageSwitch(FrameworkElement pageContent, int direction = 1)
    {
        var translate = EnsureTranslateTransform(pageContent);
        var startY = direction >= 0 ? 12.0 : -12.0;
        pageContent.Opacity = 0.25;
        translate.Y = startY;

        var fade = new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = FluentDecelerate
        };
        var slide = new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = FluentStandard
        };

        pageContent.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);

        if (pageContent is ScrollViewer sv && sv.Content is Panel rootPanel)
            StaggerChildren(rootPanel);
        else if (pageContent is Panel panel)
            StaggerChildren(panel);
    }
    private static void StaggerChildren(Panel panel)
    {
        var delay = 25;
        foreach (UIElement child in panel.Children)
        {
            if (child is FrameworkElement fe && fe.Visibility == Visibility.Visible)
            {
                var translate = EnsureTranslateTransform(fe);
                translate.Y = 10;

                var begin = TimeSpan.FromMilliseconds(delay);
                fe.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220))
                {
                    BeginTime = begin,
                    EasingFunction = FluentDecelerate
                });
                translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260))
                {
                    BeginTime = begin,
                    EasingFunction = FluentStandard
                });

                delay = Math.Min(delay + 35, 140);
            }
        }
    }

    public static void AnimateListItemIn(FrameworkElement element, int index = 0)
    {
        var translate = EnsureTranslateTransform(element);
        element.Opacity = 0;
        translate.X = -10;
        var delay = TimeSpan.FromMilliseconds(Math.Min(index * 25, 160));
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            BeginTime = delay,
            EasingFunction = FluentDecelerate
        });
        translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(260))
        {
            BeginTime = delay,
            EasingFunction = FluentStandard
        });
    }

    public static void AnimateDrawer(FrameworkElement drawer, GridLengthAnimationHelper? _, bool expand)
    {
        // Reserved for height-based log drawer animation handled via AnimateHeight
    }

    public static void AnimateHeight(FrameworkElement element, double from, double to, int durationMs = 280)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = FluentStandard
        };
        element.BeginAnimation(FrameworkElement.HeightProperty, anim);
    }

    public static void AnimateIndicator(FrameworkElement indicator, double targetY, double targetHeight)
    {
        var translate = EnsureTranslateTransform(indicator);
        var moveAnim = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = FluentSpring
        };
        var heightAnim = new DoubleAnimation(targetHeight, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = FluentStandard
        };
        translate.BeginAnimation(TranslateTransform.YProperty, moveAnim);
        indicator.BeginAnimation(FrameworkElement.HeightProperty, heightAnim);
    }

    public static void StartPulse(UIElement dot, UIElement? ring = null)
    {
        var opacityAnim = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        dot.BeginAnimation(UIElement.OpacityProperty, opacityAnim);

        if (ring is not null)
        {
            var scale = EnsureScaleTransform(ring);
            var scaleAnim = new DoubleAnimation(0.9, 2.1, TimeSpan.FromMilliseconds(1200))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = FluentDecelerate
            };
            var ringFade = new DoubleAnimation(0.75, 0.0, TimeSpan.FromMilliseconds(1200))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = FluentDecelerate
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            ring.BeginAnimation(UIElement.OpacityProperty, ringFade);
        }
    }

    public static void StopPulse(UIElement dot, UIElement? ring = null)
    {
        dot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)));
        if (ring is not null)
        {
            var scale = EnsureScaleTransform(ring);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            ring.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)));
        }
    }

    #endregion

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform translate)
            return translate;

        if (element.RenderTransform is TransformGroup group)
        {
            var existing = group.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (existing is not null)
                return existing;
            var added = new TranslateTransform(0, 0);
            group.Children.Add(added);
            return added;
        }

        var created = new TranslateTransform(0, 0);
        element.RenderTransform = created;
        return created;
    }

    private static Color TryResolveColor(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Color c)
            return c;
        return fallback;
    }
}

public sealed class GridLengthAnimationHelper { }
