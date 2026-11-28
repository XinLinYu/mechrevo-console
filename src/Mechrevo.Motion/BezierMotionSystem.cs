using System.Numerics;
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
    private static readonly UISettings UiSettings = new();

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
    /// Modal panel entrance (M2) &amp; crisp exit (M3).
    /// </summary>
    public static void AnimateModalVisibility(UIElement backdrop, FrameworkElement panel, bool show)
    {
        var bv = ElementCompositionPreview.GetElementVisual(backdrop);
        var pv = ElementCompositionPreview.GetElementVisual(panel);
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        pv.CenterPoint = new Vector3((float)(panel.ActualWidth > 0 ? panel.ActualWidth / 2.0 : 240.0), 40f, 0f);

        var c = bv.Compositor;
        var tier = show ? MotionTier.T2ExpressiveEnter : MotionTier.T3CrispExit;
        var dur = GetDuration(tier, show ? 220 : 150);
        var ease = CreateEasing(c, tier);

        var bop = c.CreateScalarKeyFrameAnimation();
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
    /// Crisp flat toast / OSD entrance (M2) and accelerated exit (M3).
    /// </summary>
    public static void AnimateOsdVisibility(UIElement osdRoot, bool show)
    {
        var v = ElementCompositionPreview.GetElementVisual(osdRoot);
        ElementCompositionPreview.SetIsTranslationEnabled(osdRoot, true);
        var c = v.Compositor;
        var tier = show ? MotionTier.T2ExpressiveEnter : MotionTier.T3CrispExit;
        var dur = GetDuration(tier, show ? 240 : 150);
        var ease = CreateEasing(c, tier);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(1f, show ? 1f : 0f, ease);
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, show ? new Vector3(0f, 14f, 0f) : Vector3.Zero);
        tr.InsertKeyFrame(1f, show ? Vector3.Zero : new Vector3(0f, 12f, 0f), ease);
        tr.Duration = dur;

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
    }

    // Legacy compatibility shims
    public static void AnimateBentoCascade(IReadOnlyList<UIElement> items) => AnimateArchitecturalReveal(items);
    public static void AttachTactileCardBehavior(FrameworkElement element, float hoverLiftY = 0f, float pressScale = 0.985f)
        => AttachFlatButtonMotion(element, pressScale: pressScale);
}
