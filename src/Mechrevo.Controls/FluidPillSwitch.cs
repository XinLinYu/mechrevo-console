using System.Numerics;
using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mechrevo.Controls;

/// <summary>
/// Signature Motion Case 4: Minimalist 36x19 Fluid Pill Switch.
/// On press, the circular white thumb subtly stretches horizontally (14 -> 17.5px),
/// then glides across the track with damped M4 spring physics and settles cleanly back to a crisp circle.
/// </summary>
public sealed class FluidPillSwitch : UserControl
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(FluidPillSwitch),
        new PropertyMetadata(false, OnIsOnChanged));

    public static readonly DependencyProperty IsLightThemeProperty = DependencyProperty.Register(
        nameof(IsLightTheme), typeof(bool), typeof(FluidPillSwitch),
        new PropertyMetadata(false, (d, _) => ((FluidPillSwitch)d).UpdateColors()));

    public event RoutedEventHandler? Toggled;

    private readonly Border _track;
    private readonly Border _thumb;
    private bool _pressed;
    private bool _hovered;
    private bool _suppressEvent;

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public bool IsLightTheme
    {
        get => (bool)GetValue(IsLightThemeProperty);
        set => SetValue(IsLightThemeProperty, value);
    }

    public FluidPillSwitch()
    {
        Width = 36;
        Height = 19;
        IsTabStop = true;
        VerticalAlignment = VerticalAlignment.Center;

        _thumb = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Colors.White),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2.5, 0, 0, 0),
            IsHitTestVisible = false
        };

        _track = new Border
        {
            Width = 36,
            Height = 19,
            CornerRadius = new CornerRadius(9.5),
            Child = _thumb
        };

        Content = _track;

        Loaded += (_, _) =>
        {
            ElementCompositionPreview.SetIsTranslationEnabled(_thumb, true);
            UpdateColors();
            AnimateThumbPosition(animate: false);
        };

        IsEnabledChanged += (_, _) =>
        {
            _track.Opacity = IsEnabled ? 1.0 : 0.55;
        };

        PointerEntered += (_, _) => { _hovered = true; UpdateColors(); };
        PointerExited += (_, _) => { _hovered = false; _pressed = false; AnimateThumbStretch(false); UpdateColors(); };
        PointerPressed += (_, e) =>
        {
            if (!IsEnabled) return;
            _pressed = true;
            CapturePointer(e.Pointer);
            AnimateThumbStretch(true);
            e.Handled = true;
        };
        PointerReleased += (_, e) =>
        {
            if (!_pressed) return;
            _pressed = false;
            ReleasePointerCapture(e.Pointer);
            AnimateThumbStretch(false);
            if (!IsEnabled) return;
            IsOn = !IsOn;
            e.Handled = true;
        };
        PointerCaptureLost += (_, _) =>
        {
            _pressed = false;
            AnimateThumbStretch(false);
        };
    }

    public void SetStateSilently(bool on)
    {
        _suppressEvent = true;
        IsOn = on;
        _suppressEvent = false;
        UpdateColors();
        AnimateThumbPosition(animate: false);
    }

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FluidPillSwitch sw)
        {
            sw.UpdateColors();
            sw.AnimateThumbPosition(animate: sw.IsLoaded && !sw._suppressEvent);
            if (!sw._suppressEvent)
                sw.Toggled?.Invoke(sw, new RoutedEventArgs());
        }
    }

    private void UpdateColors()
    {
        Color bg;
        if (IsOn)
        {
            bg = IsLightTheme
                ? (_hovered ? Color.FromArgb(255, 15, 118, 110) : Color.FromArgb(255, 13, 148, 136))
                : (_hovered ? Color.FromArgb(255, 45, 212, 191) : Color.FromArgb(255, 20, 184, 166));
        }
        else
        {
            bg = IsLightTheme
                ? (_hovered ? Color.FromArgb(255, 209, 213, 219) : Color.FromArgb(255, 229, 231, 235))
                : (_hovered ? Color.FromArgb(255, 50, 57, 71) : Color.FromArgb(255, 38, 44, 55));
        }
        _track.Background = new SolidColorBrush(bg);
    }

    private void AnimateThumbStretch(bool stretch)
    {
        if (!IsLoaded) return;
        var v = ElementCompositionPreview.GetElementVisual(_thumb);
        var c = v.Compositor;
        // Anchor inward edge so stretching stays flush inside the 36px pill track
        v.CenterPoint = new Vector3(IsOn ? 14f : 0f, 7f, 0f);
        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(1f, stretch ? new Vector3(1.25f, 0.94f, 1f) : Vector3.One,
            BezierMotionSystem.CreateEasing(c, MotionTier.T1TactileMicro));
        sc.Duration = BezierMotionSystem.GetDuration(MotionTier.T1TactileMicro, 110);
        v.StartAnimation("Scale", sc);
    }

    private void AnimateThumbPosition(bool animate)
    {
        var v = ElementCompositionPreview.GetElementVisual(_thumb);
        ElementCompositionPreview.SetIsTranslationEnabled(_thumb, true);
        float targetX = IsOn ? 17f : 0f;

        if (!animate || !BezierMotionSystem.AnimationsEnabled)
        {
            v.Properties.InsertVector3("Translation", new Vector3(targetX, 0f, 0f));
            v.Scale = Vector3.One;
            return;
        }

        var c = v.Compositor;
        var spring = c.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3(targetX, 0f, 0f);
        spring.DampingRatio = 0.78f;
        spring.Period = TimeSpan.FromMilliseconds(40 * BezierMotionSystem.DurationMultiplier);
        v.StartAnimation("Translation", spring);

        // Elastic mid-travel pill morph
        v.CenterPoint = new Vector3(7f, 7f, 0f);
        var morph = c.CreateVector3KeyFrameAnimation();
        morph.InsertKeyFrame(0f, Vector3.One);
        morph.InsertKeyFrame(0.35f, new Vector3(1.22f, 0.93f, 1f), BezierMotionSystem.CreateEasing(c, MotionTier.T1TactileMicro));
        morph.InsertKeyFrame(1f, Vector3.One, BezierMotionSystem.CreateEasing(c, MotionTier.T2ExpressiveEnter));
        morph.Duration = BezierMotionSystem.GetDuration(MotionTier.T4SpringDetent, 240);
        v.StartAnimation("Scale", morph);
    }
}
