using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.UI.ViewManagement;

namespace Mechrevo.Motion;

public enum MotionTier
{
    T1TactileMicro,     // cubic-bezier(0.20, 0.00, 0.00, 1.00) · 140ms — hover/press/nudge
    T2ExpressiveEnter,  // cubic-bezier(0.05, 0.70, 0.10, 1.00) · 260ms — architectural reveal & modal enter
    T3CrispExit,        // cubic-bezier(0.30, 0.00, 0.80, 0.15) · 160ms — clean fast exit
    T4SpringDetent,     // Spring(DampingRatio=0.80, Period=44ms) — sliding rails, switches, safety bounce
    T5OrganicBreathing  // cubic-bezier(0.45, 0.05, 0.55, 0.95) · 3600ms — ambient status pulse
}

/// <summary>
/// 5-Tier GPU DirectComposition Bezier &amp; Spring Motion Engine for 240Hz WinUI 3 rendering.
/// Designed for v3 Zero-Card Architectural Flat UI: rock-solid 1px hairlines paired with
/// continuous sliding indicators, icon micro-choreography, fluid pill switches, and organic breathing.
/// </summary>
public static class BezierMotionSystem
{
    private sealed class TransitionGeneration
    {
        public int Value;
    }

    private static readonly UISettings UiSettings = new();
    private static readonly ConditionalWeakTable<UIElement, TransitionGeneration> TransitionStates = new();

    /// <summary>1.0 = real-time 240Hz feel; 2.85 = 0.35x Slow-Motion preview.</summary>
    public static double DurationMultiplier { get; set; } = 1.0;

    /// <summary>True when on battery power (disciplines continuous ambient canvas/pulse loops).</summary>
    public static bool BatteryPowerDisciplineActive { get; set; }

    public static bool AnimationsEnabled => UiSettings.AnimationsEnabled;

    public static CompositionEasingFunction CreateEasing(Compositor compositor, MotionTier tier) => tier switch
    {
        MotionTier.T1TactileMicro     => compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.00f), new Vector2(0.00f, 1.00f)),
        MotionTier.T2ExpressiveEnter  => compositor.CreateCubicBezierEasingFunction(new Vector2(0.05f, 0.70f), new Vector2(0.10f, 1.00f)),
        MotionTier.T3CrispExit        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.30f, 0.00f), new Vector2(0.80f, 0.15f)),
        MotionTier.T4SpringDetent     => compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.08f), new Vector2(0.30f, 1.00f)),
        MotionTier.T5OrganicBreathing => compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0.05f), new Vector2(0.55f, 0.95f)),
        _                             => compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.00f), new Vector2(0.00f, 1.00f))
    };

    public static TimeSpan GetDuration(MotionTier tier, int? overrideMs = null)
    {
        if (!AnimationsEnabled) return TimeSpan.FromMilliseconds(80);
        int baseMs = overrideMs ?? tier switch
        {
            MotionTier.T1TactileMicro     => 140,
            MotionTier.T2ExpressiveEnter  => 260,
            MotionTier.T3CrispExit        => 160,
            MotionTier.T4SpringDetent     => 300,
            MotionTier.T5OrganicBreathing => 3600,
            _                             => 180
        };
        return TimeSpan.FromMilliseconds(Math.Max(50, baseMs * DurationMultiplier));
    }

    /// <summary>
    /// Exact CSS / DirectComposition cubic-bezier(x1, y1, x2, y2) solver (Newton-Raphson + bisection fallback)
    /// used to drive VSync-locked Win32 window bounds transitions along identical Bezier curves.
    /// </summary>
    public static double EvaluateCubicBezier(double progress, double x1, double y1, double x2, double y2)
    {
        if (progress <= 0.0) return 0.0;
        if (progress >= 1.0) return 1.0;

        static double Sample(double a, double b, double u)
            => ((1.0 - 3.0 * b + 3.0 * a) * u + (3.0 * b - 6.0 * a)) * u * u + 3.0 * a * u;

        static double SampleSlope(double a, double b, double u)
            => (3.0 * (1.0 - 3.0 * b + 3.0 * a) * u + 2.0 * (3.0 * b - 6.0 * a)) * u + 3.0 * a;

        double u = progress;
        for (int i = 0; i < 6; i++)
        {
            double x = Sample(x1, x2, u) - progress;
            if (Math.Abs(x) < 1e-6) break;
            double dx = SampleSlope(x1, x2, u);
            if (Math.Abs(dx) < 1e-6) break;
            u -= x / dx;
            if (u < 0.0 || u > 1.0) break;
        }

        if (u < 0.0 || u > 1.0 || Math.Abs(Sample(x1, x2, u) - progress) >= 1e-5)
        {
            double lo = 0.0, hi = 1.0;
            u = progress;
            for (int i = 0; i < 16; i++)
            {
                double x = Sample(x1, x2, u);
                if (Math.Abs(x - progress) < 1e-6) break;
                if (x < progress) lo = u; else hi = u;
                u = 0.5 * (lo + hi);
            }
        }

        return Sample(y1, y2, u);
    }

    public static double EvaluateTier(MotionTier tier, double progress) => tier switch
    {
        MotionTier.T1TactileMicro     => EvaluateCubicBezier(progress, 0.20, 0.00, 0.00, 1.00),
        MotionTier.T2ExpressiveEnter  => EvaluateCubicBezier(progress, 0.05, 0.70, 0.10, 1.00),
        MotionTier.T3CrispExit        => EvaluateCubicBezier(progress, 0.30, 0.00, 0.80, 0.15),
        MotionTier.T4SpringDetent     => EvaluateCubicBezier(progress, 0.16, 1.08, 0.30, 1.00),
        MotionTier.T5OrganicBreathing => EvaluateCubicBezier(progress, 0.45, 0.05, 0.55, 0.95),
        _                             => EvaluateCubicBezier(progress, 0.20, 0.00, 0.00, 1.00)
    };

    /// <summary>
    /// Subtle M2 architectural page enter (8px vertical rise + fade, zero harsh scaling).
    /// </summary>
    public static void AnimatePageEnter(UIElement element, float fromOffsetY = 8f, float fromScale = 1f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var comp = visual.Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);

        if (Math.Abs(fromScale - 1f) > 0.001f)
        {
            visual.CenterPoint = new Vector3((float)(element.RenderSize.Width / 2.0), (float)(element.RenderSize.Height / 2.0), 0f);
        }

        var dur = GetDuration(MotionTier.T2ExpressiveEnter, 260);
        var ease = CreateEasing(comp, MotionTier.T2ExpressiveEnter);

        var op = comp.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, 1f, ease);
        op.Duration = dur;

        var tr = comp.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(0f, AnimationsEnabled ? fromOffsetY : 0f, 0f));
        tr.InsertKeyFrame(1f, Vector3.Zero, ease);
        tr.Duration = dur;

        visual.StartAnimation("Opacity", op);
        visual.StartAnimation("Translation", tr);

        if (Math.Abs(fromScale - 1f) > 0.001f && AnimationsEnabled)
        {
            var sc = comp.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0f, new Vector3(fromScale, fromScale, 1f));
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = dur;
            visual.StartAnimation("Scale", sc);
        }
    }

    /// <summary>
    /// Choreographed Architectural Band Reveal (24ms micro-stagger between horizontal page bands,
    /// keeping the 1px hairline structure crisp while lending organic breathing depth).
    /// </summary>
    public static void AnimateArchitecturalReveal(IReadOnlyList<UIElement> bands)
    {
        for (int i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            var visual = ElementCompositionPreview.GetElementVisual(band);
            var comp = visual.Compositor;
            ElementCompositionPreview.SetIsTranslationEnabled(band, true);

            var delay = AnimationsEnabled ? TimeSpan.FromMilliseconds(i * 24 * DurationMultiplier) : TimeSpan.Zero;
            var dur = GetDuration(MotionTier.T2ExpressiveEnter, 260);
            var ease = CreateEasing(comp, MotionTier.T2ExpressiveEnter);

            visual.Opacity = 0f;

            var op = comp.CreateScalarKeyFrameAnimation();
            op.DelayTime = delay;
            op.InsertKeyFrame(0f, 0f);
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = dur;

            var tr = comp.CreateVector3KeyFrameAnimation();
            tr.DelayTime = delay;
            tr.InsertKeyFrame(0f, new Vector3(0f, AnimationsEnabled ? 8f : 0f, 0f));
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = dur;

            visual.StartAnimation("Opacity", op);
            visual.StartAnimation("Translation", tr);
        }
    }

    /// <summary>
    /// Case 1 (Vertical): Spring-detent 2.5px active edge bar along the left navigation rail.
    /// </summary>
    public static void AnimateVerticalPill(UIElement pill, float targetY, bool animate = true)
    {
        var v = ElementCompositionPreview.GetElementVisual(pill);
        ElementCompositionPreview.SetIsTranslationEnabled(pill, true);
        var c = v.Compositor;

        if (!animate || !AnimationsEnabled)
        {
            v.Properties.InsertVector3("Translation", new Vector3(0f, targetY, 0f));
            return;
        }

        var spring = c.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3(0f, targetY, 0f);
        spring.DampingRatio = 0.80f;
        spring.Period = TimeSpan.FromMilliseconds(44 * DurationMultiplier);
        v.StartAnimation("Translation", spring);
    }

    /// <summary>
    /// Case 1 (Horizontal): Continuous 2px emerald rail indicator gliding smoothly across any flush
    /// segmented strip (Performance, Battery, Lighting, Display, Graphics MUX, Bottom-Left Theme Bar).
    /// Applies damped spring translation + subtle mid-flight horizontal stretch for instrument-grade feel.
    /// </summary>
    public static void AnimateHorizontalRailIndicator(FrameworkElement indicatorBar, double targetX, double targetWidth, bool animate = true)
    {
        if (targetWidth <= 0) return;

        indicatorBar.Width = targetWidth;
        var v = ElementCompositionPreview.GetElementVisual(indicatorBar);
        ElementCompositionPreview.SetIsTranslationEnabled(indicatorBar, true);
        v.CenterPoint = new Vector3((float)(targetWidth / 2.0), (float)(Math.Max(1.0, indicatorBar.ActualHeight) / 2.0), 0f);

        if (!animate || !AnimationsEnabled)
        {
            v.Properties.InsertVector3("Translation", new Vector3((float)targetX, 0f, 0f));
            v.Scale = Vector3.One;
            return;
        }

        var c = v.Compositor;

        var spring = c.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3((float)targetX, 0f, 0f);
        spring.DampingRatio = 0.80f;
        spring.Period = TimeSpan.FromMilliseconds(44 * DurationMultiplier);
        v.StartAnimation("Translation", spring);

        // Subtle kinetic fluid stretch during slide, settling cleanly back to 1.0
        var stretch = c.CreateVector3KeyFrameAnimation();
        stretch.InsertKeyFrame(0f, Vector3.One);
        stretch.InsertKeyFrame(0.32f, new Vector3(1.10f, 1f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
        stretch.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T2ExpressiveEnter));
        stretch.Duration = GetDuration(MotionTier.T4SpringDetent, 250);
        v.StartAnimation("Scale", stretch);
    }

    /// <summary>
    /// Case 2: Bottom-left Day/Dark mode Lucide icon micro-choreography
    /// (Sun rotates +45 deg with gentle scale bloom; Moon tilts -18 deg and settles).
    /// </summary>
    public static void AnimateThemeIconChoreography(FrameworkElement iconElement, bool isSun)
    {
        if (!AnimationsEnabled) return;
        var v = ElementCompositionPreview.GetElementVisual(iconElement);
        var c = v.Compositor;
        float cx = (float)(iconElement.ActualWidth > 0 ? iconElement.ActualWidth / 2.0 : 7.5);
        float cy = (float)(iconElement.ActualHeight > 0 ? iconElement.ActualHeight / 2.0 : 7.5);
        v.CenterPoint = new Vector3(cx, cy, 0f);

        var rot = c.CreateScalarKeyFrameAnimation();
        if (isSun)
        {
            rot.InsertKeyFrame(0f, -45f);
            rot.InsertKeyFrame(1f, 0f, CreateEasing(c, MotionTier.T4SpringDetent));
        }
        else
        {
            rot.InsertKeyFrame(0f, -22f);
            rot.InsertKeyFrame(0.55f, 6f, CreateEasing(c, MotionTier.T2ExpressiveEnter));
            rot.InsertKeyFrame(1f, 0f, CreateEasing(c, MotionTier.T1TactileMicro));
        }
        rot.Duration = GetDuration(MotionTier.T4SpringDetent, 340);
        v.StartAnimation("RotationAngleInDegrees", rot);

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(0.88f, 0.88f, 1f));
        sc.InsertKeyFrame(0.45f, new Vector3(1.15f, 1.15f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
        sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T2ExpressiveEnter));
        sc.Duration = GetDuration(MotionTier.T2ExpressiveEnter, 300);
        v.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Case 2 (Companion): Soft 220ms canvas luminance cross-dissolve when toggling Dark &lt;-&gt; Daytime.
    /// </summary>
    public static void AnimateThemeCrossFade(UIElement stage)
    {
        if (!AnimationsEnabled) return;
        var v = ElementCompositionPreview.GetElementVisual(stage);
        var c = v.Compositor;
        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0.88f);
        op.InsertKeyFrame(1f, 1f, CreateEasing(c, MotionTier.T2ExpressiveEnter));
        op.Duration = GetDuration(MotionTier.T2ExpressiveEnter, 220);
        v.StartAnimation("Opacity", op);
    }

    /// <summary>
    /// Flat architectural button tactile press compression (0.975x) + damped spring release +
    /// optional Lucide icon directional hover nudge (e.g., +2,-2 for ↗ link, -3,0 for ← back).
    /// </summary>
    public static void AttachFlatButtonMotion(
        FrameworkElement element,
        FrameworkElement? iconToNudge = null,
        float hoverNudgeX = 0f,
        float hoverNudgeY = 0f,
        float pressScale = 0.975f)
    {
        if (iconToNudge is not null)
            ElementCompositionPreview.SetIsTranslationEnabled(iconToNudge, true);

        element.SizeChanged += (_, _) =>
        {
            var v = ElementCompositionPreview.GetElementVisual(element);
            v.CenterPoint = new Vector3((float)(element.ActualWidth / 2.0), (float)(element.ActualHeight / 2.0), 0f);
        };

        element.PointerEntered += (_, _) =>
        {
            if (!AnimationsEnabled || iconToNudge is null) return;
            if (Math.Abs(hoverNudgeX) < 0.01f && Math.Abs(hoverNudgeY) < 0.01f) return;
            var iv = ElementCompositionPreview.GetElementVisual(iconToNudge);
            var c = iv.Compositor;
            var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(1f, new Vector3(hoverNudgeX, hoverNudgeY, 0f), CreateEasing(c, MotionTier.T1TactileMicro));
            tr.Duration = GetDuration(MotionTier.T1TactileMicro, 140);
            iv.StartAnimation("Translation", tr);
        };

        element.PointerExited += (_, _) =>
        {
            var v = ElementCompositionPreview.GetElementVisual(element);
            var c = v.Compositor;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T1TactileMicro));
            sc.Duration = GetDuration(MotionTier.T1TactileMicro, 140);
            v.StartAnimation("Scale", sc);

            if (iconToNudge is not null)
            {
                var iv = ElementCompositionPreview.GetElementVisual(iconToNudge);
                var tr = iv.Compositor.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, Vector3.Zero, CreateEasing(iv.Compositor, MotionTier.T1TactileMicro));
                tr.Duration = GetDuration(MotionTier.T1TactileMicro, 150);
                iv.StartAnimation("Translation", tr);
            }
        };

        element.PointerPressed += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            var v = ElementCompositionPreview.GetElementVisual(element);
            v.CenterPoint = new Vector3((float)(element.ActualWidth / 2.0), (float)(element.ActualHeight / 2.0), 0f);
            var c = v.Compositor;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, new Vector3(pressScale, pressScale, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
            sc.Duration = GetDuration(MotionTier.T1TactileMicro, 100);
            v.StartAnimation("Scale", sc);
        };

        element.PointerReleased += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            var v = ElementCompositionPreview.GetElementVisual(element);
            var c = v.Compositor;
            var spring = c.CreateSpringVector3Animation();
            spring.FinalValue = Vector3.One;
            spring.DampingRatio = 0.76f;
            spring.Period = TimeSpan.FromMilliseconds(38 * DurationMultiplier);
            v.StartAnimation("Scale", spring);
        };
    }

    /// <summary>
    /// Case 3 &amp; Quick Tile Impulse: crisp wind-gust nudge or tactile icon pop (1.0 -> 1.15 -> 1.0).
    /// </summary>
    public static void TriggerIconImpulse(FrameworkElement iconElement, float impulseX = 0f, float impulseY = 0f, float scalePeak = 1.16f)
    {
        if (!AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(iconElement, true);
        var v = ElementCompositionPreview.GetElementVisual(iconElement);
        var c = v.Compositor;
        float cx = (float)(iconElement.ActualWidth > 0 ? iconElement.ActualWidth / 2.0 : 8.0);
        float cy = (float)(iconElement.ActualHeight > 0 ? iconElement.ActualHeight / 2.0 : 8.0);
        v.CenterPoint = new Vector3(cx, cy, 0f);

        if (Math.Abs(impulseX) > 0.01f || Math.Abs(impulseY) > 0.01f)
        {
            var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(0f, Vector3.Zero);
            tr.InsertKeyFrame(0.35f, new Vector3(impulseX, impulseY, 0f), CreateEasing(c, MotionTier.T1TactileMicro));
            tr.InsertKeyFrame(1f, Vector3.Zero, CreateEasing(c, MotionTier.T4SpringDetent));
            tr.Duration = GetDuration(MotionTier.T4SpringDetent, 300);
            v.StartAnimation("Translation", tr);
        }

        if (Math.Abs(scalePeak - 1f) > 0.01f)
        {
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0f, Vector3.One);
            sc.InsertKeyFrame(0.38f, new Vector3(scalePeak, scalePeak, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
            sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T2ExpressiveEnter));
            sc.Duration = GetDuration(MotionTier.T2ExpressiveEnter, 260);
            v.StartAnimation("Scale", sc);
        }
    }

    /// <summary>
    /// Center-out emerald underline expand animation for the top Ctrl+K search trigger.
    /// </summary>
    public static void AttachUnderlineExpand(FrameworkElement trigger, FrameworkElement underline)
    {
        void Init()
        {
            var uv = ElementCompositionPreview.GetElementVisual(underline);
            uv.CenterPoint = new Vector3((float)(underline.ActualWidth / 2.0), 1f, 0f);
            uv.Scale = new Vector3(0f, 1f, 1f);
        }

        underline.Loaded += (_, _) => Init();
        underline.SizeChanged += (_, _) =>
        {
            var uv = ElementCompositionPreview.GetElementVisual(underline);
            uv.CenterPoint = new Vector3((float)(underline.ActualWidth / 2.0), 1f, 0f);
        };

        trigger.PointerEntered += (_, _) =>
        {
            var uv = ElementCompositionPreview.GetElementVisual(underline);
            uv.CenterPoint = new Vector3((float)(underline.ActualWidth / 2.0), 1f, 0f);
            var c = uv.Compositor;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T2ExpressiveEnter));
            sc.Duration = GetDuration(MotionTier.T2ExpressiveEnter, 220);
            uv.StartAnimation("Scale", sc);
        };

        trigger.PointerExited += (_, _) =>
        {
            var uv = ElementCompositionPreview.GetElementVisual(underline);
            var c = uv.Compositor;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, new Vector3(0f, 1f, 1f), CreateEasing(c, MotionTier.T3CrispExit));
            sc.Duration = GetDuration(MotionTier.T3CrispExit, 150);
            uv.StartAnimation("Scale", sc);
        };
    }

    /// <summary>
    /// Case 6 (Status Pulse): M5 3.6s organic GPU breathing ring on the bottom-left live status dot.
    /// </summary>
    public static void StartBreathingPulse(FrameworkElement halo)
    {
        void Start()
        {
            var v = ElementCompositionPreview.GetElementVisual(halo);
            if (!AnimationsEnabled)
            {
                v.Opacity = 0f;
                return;
            }
            var c = v.Compositor;
            float cx = (float)(halo.ActualWidth > 0 ? halo.ActualWidth / 2.0 : 4.0);
            float cy = (float)(halo.ActualHeight > 0 ? halo.ActualHeight / 2.0 : 4.0);
            v.CenterPoint = new Vector3(cx, cy, 0f);

            var ease = CreateEasing(c, MotionTier.T5OrganicBreathing);
            var dur = TimeSpan.FromMilliseconds(3600);

            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0f, Vector3.One);
            sc.InsertKeyFrame(0.60f, new Vector3(2.2f, 2.2f, 1f), ease);
            sc.InsertKeyFrame(1f, new Vector3(2.2f, 2.2f, 1f));
            sc.Duration = dur;
            sc.IterationBehavior = AnimationIterationBehavior.Forever;

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0f, 0.58f);
            op.InsertKeyFrame(0.60f, 0.0f, ease);
            op.InsertKeyFrame(1f, 0.0f);
            op.Duration = dur;
            op.IterationBehavior = AnimationIterationBehavior.Forever;

            v.StartAnimation("Scale", sc);
            v.StartAnimation("Opacity", op);
        }

        if (halo.IsLoaded) Start();
        else halo.Loaded += (_, _) => Start();

        halo.SizeChanged += (_, _) =>
        {
            if (halo.ActualWidth > 0 && halo.ActualHeight > 0)
            {
                var v = ElementCompositionPreview.GetElementVisual(halo);
                v.CenterPoint = new Vector3((float)(halo.ActualWidth / 2.0), (float)(halo.ActualHeight / 2.0), 0f);
            }
        };
    }

    /// <summary>
    /// Shows a modal overlay safely: cancels any pending close collapse, restores hit-testing,
    /// sets Visibility=Visible, and plays the M2 entrance animation.
    /// </summary>
    public static void ShowModal(UIElement backdrop, FrameworkElement panel)
    {
        var state = TransitionStates.GetOrCreateValue(backdrop);
        state.Value++;
        backdrop.IsHitTestVisible = true;
        backdrop.Visibility = Visibility.Visible;
        AnimateModalVisibility(backdrop, panel, show: true);
    }

    /// <summary>
    /// Hides a modal overlay safely: immediately disables hit-testing so clicks pass through to
    /// underlying controls (e.g. top banner &amp; caption buttons), plays the M3 exit animation, and
    /// collapses Visibility via a GC-safe, generation-guarded timer (immune to WinRT DispatcherQueueTimer GC
    /// and rapid close/reopen race conditions).
    /// </summary>
    public static void HideModal(UIElement backdrop, FrameworkElement panel, Action? onHidden = null)
    {
        if (backdrop.Visibility != Visibility.Visible)
        {
            backdrop.IsHitTestVisible = false;
            onHidden?.Invoke();
            return;
        }

        var state = TransitionStates.GetOrCreateValue(backdrop);
        if (!backdrop.IsHitTestVisible)
            return;

        int gen = ++state.Value;
        backdrop.IsHitTestVisible = false;

        if (!AnimationsEnabled)
        {
            var bv = ElementCompositionPreview.GetElementVisual(backdrop);
            bv.StopAnimation("Opacity");
            bv.Opacity = 0f;
            backdrop.Visibility = Visibility.Collapsed;
            onHidden?.Invoke();
            return;
        }

        AnimateModalVisibility(backdrop, panel, show: false);
        int delayMs = Math.Max(80, (int)Math.Ceiling(GetDuration(MotionTier.T3CrispExit, 150).TotalMilliseconds) + 20);
        var dq = backdrop.DispatcherQueue;

        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            void Collapse()
            {
                if (state.Value != gen) return;
                backdrop.Visibility = Visibility.Collapsed;
                backdrop.IsHitTestVisible = false;
                onHidden?.Invoke();
            }

            if (dq is not null)
                dq.TryEnqueue(Collapse);
            else
                Collapse();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Modal panel entrance (M2) &amp; crisp exit (M3).
    /// </summary>
    public static void AnimateModalVisibility(UIElement backdrop, FrameworkElement panel, bool show)
    {
        var bv = ElementCompositionPreview.GetElementVisual(backdrop);
        var pv = ElementCompositionPreview.GetElementVisual(panel);
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        pv.CenterPoint = new Vector3((float)(panel.ActualWidth > 0 ? panel.ActualWidth / 2.0 : 240.0), 40f, 0f);

        if (!AnimationsEnabled)
        {
            bv.StopAnimation("Opacity");
            pv.StopAnimation("Translation");
            pv.StopAnimation("Scale");
            bv.Opacity = show ? 1f : 0f;
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            pv.Scale = Vector3.One;
            return;
        }

        var c = bv.Compositor;
        var tier = show ? MotionTier.T2ExpressiveEnter : MotionTier.T3CrispExit;
        var dur = GetDuration(tier, show ? 220 : 150);
        var ease = CreateEasing(c, tier);

        var bop = c.CreateScalarKeyFrameAnimation();
        if (show) bop.InsertKeyFrame(0f, 0f);
        bop.InsertKeyFrame(1f, show ? 1f : 0f, ease);
        bop.Duration = dur;
        bv.StartAnimation("Opacity", bop);

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, show ? new Vector3(0f, -10f, 0f) : Vector3.Zero);
        tr.InsertKeyFrame(1f, show ? Vector3.Zero : new Vector3(0f, -8f, 0f), ease);
        tr.Duration = dur;

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, show ? new Vector3(0.965f, 0.965f, 1f) : Vector3.One);
        sc.InsertKeyFrame(1f, show ? Vector3.One : new Vector3(0.97f, 0.97f, 1f), ease);
        sc.Duration = dur;

        pv.StartAnimation("Translation", tr);
        pv.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Shows an OSD/toast banner safely, cancelling any pending hide collapse.
    /// </summary>
    public static void ShowOsd(UIElement osdRoot)
    {
        var state = TransitionStates.GetOrCreateValue(osdRoot);
        state.Value++;
        osdRoot.Visibility = Visibility.Visible;
        AnimateOsdVisibility(osdRoot, show: true);
    }

    /// <summary>
    /// Hides an OSD/toast banner with a GC-safe, generation-guarded collapse delay.
    /// </summary>
    public static void HideOsd(UIElement osdRoot)
    {
        if (osdRoot.Visibility != Visibility.Visible) return;
        var state = TransitionStates.GetOrCreateValue(osdRoot);
        int gen = ++state.Value;

        if (!AnimationsEnabled)
        {
            var v = ElementCompositionPreview.GetElementVisual(osdRoot);
            v.StopAnimation("Opacity");
            v.Opacity = 0f;
            osdRoot.Visibility = Visibility.Collapsed;
            return;
        }

        AnimateOsdVisibility(osdRoot, show: false);
        int delayMs = Math.Max(80, (int)Math.Ceiling(GetDuration(MotionTier.T3CrispExit, 150).TotalMilliseconds) + 30);
        var dq = osdRoot.DispatcherQueue;

        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            void Collapse()
            {
                if (state.Value != gen) return;
                osdRoot.Visibility = Visibility.Collapsed;
            }

            if (dq is not null)
                dq.TryEnqueue(Collapse);
            else
                Collapse();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Crisp flat toast / OSD entrance (M2) and accelerated exit (M3).
    /// </summary>
    public static void AnimateOsdVisibility(UIElement osdRoot, bool show)
    {
        var v = ElementCompositionPreview.GetElementVisual(osdRoot);
        ElementCompositionPreview.SetIsTranslationEnabled(osdRoot, true);
        if (!AnimationsEnabled)
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = show ? 1f : 0f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        var c = v.Compositor;
        var tier = show ? MotionTier.T2ExpressiveEnter : MotionTier.T3CrispExit;
        var dur = GetDuration(tier, show ? 240 : 150);
        var ease = CreateEasing(c, tier);

        var op = c.CreateScalarKeyFrameAnimation();
        if (show) op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, show ? 1f : 0f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, show ? new Vector3(0f, 14f, 0f) : Vector3.Zero);
        tr.InsertKeyFrame(1f, show ? Vector3.Zero : new Vector3(0f, 12f, 0f), ease);
        tr.Duration = dur;

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
    }

    /// <summary>
    /// Crisp entrance for the compact Emerald Teal titlebar upgrade badge (M2 Expressive Enter).
    /// </summary>
    public static void AnimateUpdateBadgeEnter(FrameworkElement badge)
    {
        var v = ElementCompositionPreview.GetElementVisual(badge);
        ElementCompositionPreview.SetIsTranslationEnabled(badge, true);
        float cx = (float)(badge.ActualWidth > 0 ? badge.ActualWidth / 2.0 : 11.0);
        float cy = (float)(badge.ActualHeight > 0 ? badge.ActualHeight / 2.0 : 11.0);
        v.CenterPoint = new Vector3(cx, cy, 0f);

        if (!AnimationsEnabled)
        {
            v.Opacity = 1f;
            v.Scale = Vector3.One;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        var c = v.Compositor;
        var dur = GetDuration(MotionTier.T2ExpressiveEnter, 260);
        var ease = CreateEasing(c, MotionTier.T2ExpressiveEnter);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, 1f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(-6f, 0f, 0f));
        tr.InsertKeyFrame(1f, Vector3.Zero, ease);
        tr.Duration = dur;

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(0.76f, 0.76f, 1f));
        sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T4SpringDetent));
        sc.Duration = GetDuration(MotionTier.T4SpringDetent, 300);

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
        v.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Refined dual-layer Bezier choreography for the compact titlebar upgrade pill:
    /// - Hollow 1px sonar ring gently expands along cubic-bezier(0.16, 1.0, 0.30, 1.0)
    /// - Crisp Lucide arrow gently floats downward (downloading) or lifts subtly upward (ready)
    /// </summary>
    public static void StartUpdateBadgeAmbientMotion(FrameworkElement sonarRing, FrameworkElement arrowIcon, bool isDownloading)
    {
        void Apply()
        {
            var rv = ElementCompositionPreview.GetElementVisual(sonarRing);
            var av = ElementCompositionPreview.GetElementVisual(arrowIcon);
            ElementCompositionPreview.SetIsTranslationEnabled(arrowIcon, true);

            rv.StopAnimation("Scale");
            rv.StopAnimation("Opacity");
            av.StopAnimation("Translation");

            if (!AnimationsEnabled || BatteryPowerDisciplineActive)
            {
                rv.Opacity = 0f;
                rv.Scale = Vector3.One;
                av.Properties.InsertVector3("Translation", Vector3.Zero);
                return;
            }

            float rcx = (float)(sonarRing.ActualWidth > 0 ? sonarRing.ActualWidth / 2.0 : 11.0);
            float rcy = (float)(sonarRing.ActualHeight > 0 ? sonarRing.ActualHeight / 2.0 : 11.0);
            rv.CenterPoint = new Vector3(rcx, rcy, 0f);

            var c = rv.Compositor;
            var ringEase = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.00f), new Vector2(0.30f, 1.00f));
            var ringDur = TimeSpan.FromMilliseconds(isDownloading ? 2200 : 3200);

            var rScale = c.CreateVector3KeyFrameAnimation();
            rScale.InsertKeyFrame(0f, Vector3.One);
            rScale.InsertKeyFrame(0.56f, new Vector3(1.46f, 1.46f, 1f), ringEase);
            rScale.InsertKeyFrame(1f, new Vector3(1.46f, 1.46f, 1f));
            rScale.Duration = ringDur;
            rScale.IterationBehavior = AnimationIterationBehavior.Forever;

            var rOp = c.CreateScalarKeyFrameAnimation();
            rOp.InsertKeyFrame(0f, isDownloading ? 0.50f : 0.45f);
            rOp.InsertKeyFrame(0.56f, 0f, ringEase);
            rOp.InsertKeyFrame(1f, 0f);
            rOp.Duration = ringDur;
            rOp.IterationBehavior = AnimationIterationBehavior.Forever;

            rv.StartAnimation("Scale", rScale);
            rv.StartAnimation("Opacity", rOp);

            var breathEase = CreateEasing(c, MotionTier.T5OrganicBreathing);
            var arrowTr = c.CreateVector3KeyFrameAnimation();
            if (isDownloading)
            {
                arrowTr.InsertKeyFrame(0f, new Vector3(0f, -1.3f, 0f));
                arrowTr.InsertKeyFrame(0.50f, new Vector3(0f, 1.5f, 0f), breathEase);
                arrowTr.InsertKeyFrame(1f, new Vector3(0f, -1.3f, 0f), breathEase);
                arrowTr.Duration = TimeSpan.FromMilliseconds(1450);
            }
            else
            {
                arrowTr.InsertKeyFrame(0f, Vector3.Zero);
                arrowTr.InsertKeyFrame(0.24f, new Vector3(0f, -1.7f, 0f), CreateEasing(c, MotionTier.T2ExpressiveEnter));
                arrowTr.InsertKeyFrame(0.50f, Vector3.Zero, breathEase);
                arrowTr.InsertKeyFrame(1f, Vector3.Zero);
                arrowTr.Duration = TimeSpan.FromMilliseconds(3200);
            }
            arrowTr.IterationBehavior = AnimationIterationBehavior.Forever;
            av.StartAnimation("Translation", arrowTr);
        }

        if (sonarRing.IsLoaded) Apply();
        else sonarRing.Loaded += (_, _) => Apply();

        sonarRing.SizeChanged += (_, _) =>
        {
            if (sonarRing.ActualWidth > 0 && sonarRing.ActualHeight > 0)
            {
                var rv = ElementCompositionPreview.GetElementVisual(sonarRing);
                rv.CenterPoint = new Vector3((float)(sonarRing.ActualWidth / 2.0), (float)(sonarRing.ActualHeight / 2.0), 0f);
            }
        };
    }

    public static void StopUpdateBadgeAmbientMotion(FrameworkElement sonarRing, FrameworkElement arrowIcon)
    {
        var rv = ElementCompositionPreview.GetElementVisual(sonarRing);
        var av = ElementCompositionPreview.GetElementVisual(arrowIcon);
        rv.StopAnimation("Scale");
        rv.StopAnimation("Opacity");
        rv.Opacity = 0f;
        rv.Scale = Vector3.One;
        av.StopAnimation("Translation");
        ElementCompositionPreview.SetIsTranslationEnabled(arrowIcon, true);
        av.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    /// <summary>
    /// Unified Bezier micro-choreography for frameless window caption buttons (Minimize / Maximize-Restore / Close).
    /// </summary>
    public static void AttachWindowCaptionMotion(FrameworkElement button, FrameworkElement icon, string role)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(icon, true);

        void SyncCenter()
        {
            var iv = ElementCompositionPreview.GetElementVisual(icon);
            float cx = (float)(icon.ActualWidth > 0 ? icon.ActualWidth / 2.0 : 6.75);
            float cy = (float)(icon.ActualHeight > 0 ? icon.ActualHeight / 2.0 : 6.75);
            iv.CenterPoint = new Vector3(cx, cy, 0f);
        }

        icon.Loaded += (_, _) => SyncCenter();
        icon.SizeChanged += (_, _) => SyncCenter();

        button.PointerEntered += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            SyncCenter();
            var iv = ElementCompositionPreview.GetElementVisual(icon);
            var c = iv.Compositor;

            if (role == "min")
            {
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(1f, new Vector3(0f, 1.8f, 0f), CreateEasing(c, MotionTier.T1TactileMicro));
                tr.Duration = GetDuration(MotionTier.T1TactileMicro, 150);
                iv.StartAnimation("Translation", tr);
            }
            else if (role == "max")
            {
                var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(1f, new Vector3(1.10f, 1.10f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
                sc.Duration = GetDuration(MotionTier.T1TactileMicro, 150);
                iv.StartAnimation("Scale", sc);
            }
            else if (role == "close")
            {
                var rot = c.CreateScalarKeyFrameAnimation();
                rot.InsertKeyFrame(1f, 90f, CreateEasing(c, MotionTier.T2ExpressiveEnter));
                rot.Duration = GetDuration(MotionTier.T2ExpressiveEnter, 220);
                iv.StartAnimation("RotationAngleInDegrees", rot);

                var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(1f, new Vector3(1.08f, 1.08f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
                sc.Duration = GetDuration(MotionTier.T1TactileMicro, 150);
                iv.StartAnimation("Scale", sc);
            }
        };

        button.PointerExited += (_, _) =>
        {
            SyncCenter();
            var iv = ElementCompositionPreview.GetElementVisual(icon);
            var c = iv.Compositor;
            var ease = CreateEasing(c, MotionTier.T1TactileMicro);
            var dur = GetDuration(MotionTier.T1TactileMicro, 160);

            var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = dur;
            iv.StartAnimation("Translation", tr);

            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = dur;
            iv.StartAnimation("Scale", sc);

            if (role == "close")
            {
                var rot = c.CreateScalarKeyFrameAnimation();
                rot.InsertKeyFrame(1f, 0f, ease);
                rot.Duration = dur;
                iv.StartAnimation("RotationAngleInDegrees", rot);
            }
        };

        button.PointerPressed += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            SyncCenter();
            var iv = ElementCompositionPreview.GetElementVisual(icon);
            var c = iv.Compositor;
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(1f, new Vector3(0.86f, 0.86f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
            sc.Duration = GetDuration(MotionTier.T1TactileMicro, 95);
            iv.StartAnimation("Scale", sc);
        };

        button.PointerReleased += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            SyncCenter();
            var iv = ElementCompositionPreview.GetElementVisual(icon);
            var c = iv.Compositor;
            var spring = c.CreateSpringVector3Animation();
            spring.FinalValue = Vector3.One;
            spring.DampingRatio = 0.74f;
            spring.Period = TimeSpan.FromMilliseconds(38 * DurationMultiplier);
            iv.StartAnimation("Scale", spring);
        };
    }

    /// <summary>
    /// Spring glyph morph pop when Maximize <-> Restore toggles.
    /// </summary>
    public static void AnimateCaptionGlyphSwap(FrameworkElement icon)
    {
        if (!AnimationsEnabled) return;
        var iv = ElementCompositionPreview.GetElementVisual(icon);
        float cx = (float)(icon.ActualWidth > 0 ? icon.ActualWidth / 2.0 : 6.25);
        float cy = (float)(icon.ActualHeight > 0 ? icon.ActualHeight / 2.0 : 6.25);
        iv.CenterPoint = new Vector3(cx, cy, 0f);

        var c = iv.Compositor;
        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(0.76f, 0.76f, 1f));
        sc.InsertKeyFrame(0.45f, new Vector3(1.12f, 1.12f, 1f), CreateEasing(c, MotionTier.T1TactileMicro));
        sc.InsertKeyFrame(1f, Vector3.One, CreateEasing(c, MotionTier.T4SpringDetent));
        sc.Duration = GetDuration(MotionTier.T4SpringDetent, 240);
        iv.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Smooth M2 Expressive Enter on main shell when window launches or restores from taskbar minimize.
    /// </summary>
    public static void AnimateWindowContentEnter(FrameworkElement rootShell, float fromOffsetY = 14f, float fromScale = 0.978f)
    {
        var v = ElementCompositionPreview.GetElementVisual(rootShell);
        ElementCompositionPreview.SetIsTranslationEnabled(rootShell, true);
        float cx = (float)(rootShell.ActualWidth > 0 ? rootShell.ActualWidth / 2.0 : 680.0);
        float cy = (float)(rootShell.ActualHeight > 0 ? rootShell.ActualHeight / 2.0 : 420.0);
        v.CenterPoint = new Vector3(cx, cy, 0f);

        if (!AnimationsEnabled)
        {
            v.Opacity = 1f;
            v.Scale = Vector3.One;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        var c = v.Compositor;
        var dur = GetDuration(MotionTier.T2ExpressiveEnter, 220);
        var ease = CreateEasing(c, MotionTier.T2ExpressiveEnter);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, 1f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(0f, fromOffsetY, 0f));
        tr.InsertKeyFrame(1f, Vector3.Zero, ease);
        tr.Duration = dur;

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(fromScale, fromScale, 1f));
        sc.InsertKeyFrame(1f, Vector3.One, ease);
        sc.Duration = dur;

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
        v.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Crisp M3 accelerated convergence exit for window Minimize, Minimize-to-Tray, and Exit.
    /// </summary>
    public static void AnimateWindowContentExit(FrameworkElement rootShell, float targetScale = 0.955f, float targetOffsetX = 0f, float targetOffsetY = 20f, int durationMs = 155)
    {
        var v = ElementCompositionPreview.GetElementVisual(rootShell);
        ElementCompositionPreview.SetIsTranslationEnabled(rootShell, true);
        float cx = (float)(rootShell.ActualWidth > 0 ? rootShell.ActualWidth / 2.0 : 680.0);
        float cy = (float)(rootShell.ActualHeight > 0 ? rootShell.ActualHeight / 2.0 : 420.0);
        v.CenterPoint = new Vector3(cx, cy, 0f);

        if (!AnimationsEnabled) return;

        var c = v.Compositor;
        var dur = GetDuration(MotionTier.T3CrispExit, durationMs);
        var ease = CreateEasing(c, MotionTier.T3CrispExit);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(1f, 0f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(1f, new Vector3(targetOffsetX, targetOffsetY, 0f), ease);
        tr.Duration = dur;

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(1f, new Vector3(targetScale, targetScale, 1f), ease);
        sc.Duration = dur;

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
        v.StartAnimation("Scale", sc);
    }

    /// <summary>
    /// Resets shell transform immediately after SW_MINIMIZE so taskbar restore starts clean.
    /// </summary>
    public static void ResetWindowContentTransform(FrameworkElement rootShell)
    {
        var v = ElementCompositionPreview.GetElementVisual(rootShell);
        ElementCompositionPreview.SetIsTranslationEnabled(rootShell, true);
        v.StopAnimation("Opacity");
        v.StopAnimation("Translation");
        v.StopAnimation("Scale");
        v.Opacity = 1f;
        v.Scale = Vector3.One;
        v.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    /// <summary>
    /// GPU DirectComposition 240Hz continuous spinner rotation (runs independently on composition thread,
    /// immune to main-thread pauses and respecting reduced-motion preferences).
    /// </summary>
    public static void StartSpinnerRotation(FrameworkElement spinner, int periodMs = 780)
    {
        var v = ElementCompositionPreview.GetElementVisual(spinner);
        float w = (float)(spinner.ActualWidth > 0 ? spinner.ActualWidth : (double.IsNaN(spinner.Width) ? 14.0 : spinner.Width));
        float h = (float)(spinner.ActualHeight > 0 ? spinner.ActualHeight : (double.IsNaN(spinner.Height) ? 14.0 : spinner.Height));
        v.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);
        v.StopAnimation("RotationAngleInDegrees");

        if (!AnimationsEnabled)
        {
            v.RotationAngleInDegrees = 0f;
            return;
        }

        var c = v.Compositor;
        var linear = c.CreateLinearEasingFunction();
        var rot = c.CreateScalarKeyFrameAnimation();
        rot.InsertKeyFrame(0f, 0f);
        rot.InsertKeyFrame(1f, 360f, linear);
        rot.Duration = TimeSpan.FromMilliseconds(Math.Max(320, periodMs * DurationMultiplier));
        rot.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("RotationAngleInDegrees", rot);
    }

    public static void StopSpinnerRotation(FrameworkElement spinner)
    {
        var v = ElementCompositionPreview.GetElementVisual(spinner);
        v.StopAnimation("RotationAngleInDegrees");
        v.RotationAngleInDegrees = 0f;
    }

    /// <summary>
    /// Subtle GPU opacity pulse on a 2px segmented-strip rail bar while an asynchronous hardware write is in flight.
    /// </summary>
    public static void StartRailShimmerPulse(FrameworkElement railBar)
    {
        var v = ElementCompositionPreview.GetElementVisual(railBar);
        v.StopAnimation("Opacity");
        if (!AnimationsEnabled)
        {
            v.Opacity = 0.72f;
            return;
        }

        var c = v.Compositor;
        var ease = CreateEasing(c, MotionTier.T5OrganicBreathing);
        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 1.0f);
        op.InsertKeyFrame(0.5f, 0.34f, ease);
        op.InsertKeyFrame(1f, 1.0f, ease);
        op.Duration = TimeSpan.FromMilliseconds(760);
        op.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("Opacity", op);
    }

    public static void StopRailShimmerPulse(FrameworkElement railBar)
    {
        var v = ElementCompositionPreview.GetElementVisual(railBar);
        v.StopAnimation("Opacity");
        v.Opacity = 1.0f;
    }

    // Legacy compatibility shims
    public static void AnimateBentoCascade(IReadOnlyList<UIElement> items) => AnimateArchitecturalReveal(items);
    public static void AttachTactileCardBehavior(FrameworkElement element, float hoverLiftY = 0f, float pressScale = 0.985f)
        => AttachFlatButtonMotion(element, pressScale: pressScale);
}
