using System.Numerics;
using Mechrevo.Motion;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace Mechrevo.Controls;

/// <summary>
/// GPU-accelerated Win2D circular battery orb featuring a dual-layer interleaved liquid wave
/// charging animation inside the circle. Auto-pauses when unloaded or idle to guarantee near-zero CPU/GPU overhead.
/// </summary>
public sealed class LiquidBatteryOrbControl : UserControl
{
    private readonly CanvasAnimatedControl _canvas;

    private int? _targetPercent;
    private float _displayPercent;
    private bool _isConnected;
    private bool _isCharging;
    private bool _isLightTheme;
    private bool _isLoaded;
    private bool _externalPaused;

    private float _phaseFront;
    private float _phaseBack;
    private float _boltPulsePhase;
    private readonly float[] _bubblePhase = { 0.12f, 0.54f, 0.83f };

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set
        {
            if (_isLightTheme != value)
            {
                _isLightTheme = value;
                _canvas.Invalidate();
            }
        }
    }

    public LiquidBatteryOrbControl()
    {
        Width = 104;
        Height = 104;
        IsTabStop = false;
        IsHitTestVisible = false;

        _canvas = new CanvasAnimatedControl
        {
            Width = 104,
            Height = 104,
            ClearColor = Colors.Transparent,
            TargetElapsedTime = TimeSpan.FromMilliseconds(16.6),
            Paused = true
        };
        _canvas.Update += OnUpdate;
        _canvas.Draw += OnDraw;

        Loaded += (_, _) =>
        {
            _isLoaded = true;
            UpdateAnimationPauseState();
            _canvas.Invalidate();
        };
        Unloaded += (_, _) =>
        {
            _isLoaded = false;
            _canvas.Paused = true;
        };

        Content = _canvas;
    }

    public void SetBatteryState(int? batteryPercent, bool isConnected, bool isCharging, bool isLightTheme)
    {
        bool hadValue = _targetPercent.HasValue;
        _targetPercent = batteryPercent.HasValue ? Math.Clamp(batteryPercent.Value, 0, 100) : null;
        _isConnected = isConnected;
        _isCharging = isConnected && isCharging && _targetPercent.HasValue;
        _isLightTheme = isLightTheme;

        if (!hadValue && _targetPercent.HasValue)
            _displayPercent = _targetPercent.Value;
        else if (!_targetPercent.HasValue)
            _displayPercent = 0f;

        UpdateAnimationPauseState();
        _canvas.Invalidate();
    }

    public void SetExternalPaused(bool paused)
    {
        _externalPaused = paused;
        UpdateAnimationPauseState();
    }

    private void UpdateAnimationPauseState()
    {
        if (!_isLoaded || _externalPaused)
        {
            _canvas.Paused = true;
            return;
        }

        bool needsLerp = _targetPercent.HasValue && Math.Abs(_displayPercent - _targetPercent.Value) > 0.25f;
        bool animateWave = _isCharging && BezierMotionSystem.AnimationsEnabled;
        _canvas.Paused = !(needsLerp || animateWave);
    }

    private void OnUpdate(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        float dt = (float)Math.Clamp(args.Timing.ElapsedTime.TotalSeconds, 0.004, 0.05);
        _canvas.TargetElapsedTime = BezierMotionSystem.BatteryPowerDisciplineActive
            ? TimeSpan.FromMilliseconds(33.3)
            : TimeSpan.FromMilliseconds(16.6);

        bool stillLerping = false;
        if (_targetPercent.HasValue)
        {
            float diff = _targetPercent.Value - _displayPercent;
            if (Math.Abs(diff) > 0.15f)
            {
                _displayPercent += diff * Math.Min(1f, dt * 7.5f);
                stillLerping = true;
            }
            else
            {
                _displayPercent = _targetPercent.Value;
            }
        }

        if (_isCharging && BezierMotionSystem.AnimationsEnabled)
        {
            // Dual-layer interleaved wave phases moving in opposite directions at distinct harmonic speeds
            _phaseFront = (_phaseFront + dt * 3.15f) % (MathF.PI * 2f);
            _phaseBack = (_phaseBack - dt * 2.15f + MathF.PI * 2f) % (MathF.PI * 2f);
            _boltPulsePhase = (_boltPulsePhase + dt * 3.6f) % (MathF.PI * 2f);

            for (int i = 0; i < _bubblePhase.Length; i++)
            {
                float speed = 0.28f + i * 0.09f;
                _bubblePhase[i] = (_bubblePhase[i] + dt * speed) % 1f;
            }
        }
        else if (!stillLerping)
        {
            _canvas.Paused = true;
        }
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        bool light = _isLightTheme;
        ds.Clear(light ? Colors.White : Color.FromArgb(255, 17, 19, 24));
        ds.Antialiasing = CanvasAntialiasing.Antialiased;

        float size = MathF.Min((float)sender.Size.Width, (float)sender.Size.Height);
        if (size < 40f) return;

        float cx = size * 0.5f;
        float cy = size * 0.5f;
        float outerR = size * 0.5f - 2.5f;
        float innerR = outerR - 2.2f;

        Color subtleBg = light ? Color.FromArgb(255, 248, 250, 252) : Color.FromArgb(255, 21, 24, 32);
        Color neutralRing = light ? Color.FromArgb(255, 209, 213, 219) : Color.FromArgb(255, 50, 57, 71);
        Color primaryTxt = light ? Color.FromArgb(255, 17, 24, 39) : Color.FromArgb(255, 243, 244, 246);
        Color mutedTxt = Color.FromArgb(255, 107, 114, 128);

        Color accent = !_isConnected
            ? mutedTxt
            : _isCharging
                ? (light ? Color.FromArgb(255, 22, 163, 74) : Color.FromArgb(255, 34, 197, 94))
                : (_targetPercent.HasValue && _targetPercent.Value <= 20)
                    ? (light ? Color.FromArgb(255, 225, 29, 72) : Color.FromArgb(255, 244, 63, 94))
                    : (light ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166));

        // 1. Subtle circular backdrop
        ds.FillCircle(cx, cy, innerR, subtleBg);

        // 2. Clipped Dual-Layer Interleaved Liquid Fill inside Circle
        if (_targetPercent.HasValue)
        {
            float pctFrac = Math.Clamp(_displayPercent / 100f, 0f, 1f);
            float topY = cy - innerR;
            float bottomY = cy + innerR;
            float baseWaterY = bottomY - pctFrac * (innerR * 2f);

            // Taper amplitude gently near 0% and 100% so liquid wave remains physically natural
            float edgeTaper = MathF.Sin(pctFrac * MathF.PI);
            float activeAmp = _isCharging ? (2.2f + 3.4f * MathF.Max(0.25f, edgeTaper)) : 1.1f;

            using var clipGeom = CanvasGeometry.CreateCircle(sender, cx, cy, innerR);
            using (ds.CreateLayer(1f, clipGeom))
            {
                // Back liquid wave (interleaved opposite drift & phase)
                byte backAlpha = !_isConnected ? (byte)42 : (light ? (byte)74 : (byte)88);
                var backCol = Color.FromArgb(backAlpha, accent.R, accent.G, accent.B);
                using (var backWave = BuildWaveGeometry(sender, cx - innerR - 4f, cx + innerR + 4f, bottomY + 4f,
                           baseWaterY - (_isCharging ? 1.2f : 0f), activeAmp * 0.92f, frequency: 0.068f, phase: _phaseBack + 1.4f))
                {
                    ds.FillGeometry(backWave, backCol);
                }

                // Front liquid wave (interleaved main crest)
                byte frontAlpha = !_isConnected ? (byte)64 : (light ? (byte)132 : (byte)154);
                var frontCol = Color.FromArgb(frontAlpha, accent.R, accent.G, accent.B);
                using (var frontWave = BuildWaveGeometry(sender, cx - innerR - 4f, cx + innerR + 4f, bottomY + 4f,
                           baseWaterY + (_isCharging ? 1.0f : 0f), activeAmp, frequency: 0.082f, phase: _phaseFront))
                {
                    ds.FillGeometry(frontWave, frontCol);
                }

                // Crisp subtle highlight along front liquid meniscus during charging
                if (_isCharging && pctFrac > 0.04f && pctFrac < 0.97f)
                {
                    var crestCol = Color.FromArgb(light ? (byte)165 : (byte)195, 255, 255, 255);
                    using var crestPath = BuildWaveLineGeometry(sender, cx - innerR - 2f, cx + innerR + 2f,
                        baseWaterY + 1.0f, activeAmp, frequency: 0.082f, phase: _phaseFront);
                    ds.DrawGeometry(crestPath, crestCol, 1.15f);

                    // Subtle rising energy micro-bubbles
                    float liquidHeight = Math.Max(6f, bottomY - baseWaterY);
                    if (liquidHeight > 14f)
                    {
                        float[] xOffsets = { -16f, 4f, 18f };
                        float[] radii = { 1.7f, 2.2f, 1.5f };
                        for (int i = 0; i < _bubblePhase.Length; i++)
                        {
                            float p = _bubblePhase[i];
                            float by = bottomY - 3f - p * (liquidHeight - 6f);
                            float bx = cx + xOffsets[i] + MathF.Sin(p * MathF.PI * 2f + i) * 3.5f;
                            byte ba = (byte)(MathF.Sin(p * MathF.PI) * (light ? 120f : 145f));
                            ds.FillCircle(bx, by, radii[i], Color.FromArgb(ba, 255, 255, 255));
                        }
                    }
                }
            }
        }

        // 3. Crisp outer circular frame
        Color ringColor = _targetPercent.HasValue && _isConnected ? accent : neutralRing;
        ds.DrawCircle(cx, cy, outerR, ringColor, 1.85f);

        // 4. High-contrast centered readout (Percentage + Subtitle + Charging Bolt)
        string pctText = _targetPercent.HasValue ? $"{_targetPercent.Value}%" : "—";
        string subText = !_isConnected
            ? (_targetPercent.HasValue ? "上次电量" : "未连接")
            : !_targetPercent.HasValue
                ? "暂不支持"
                : _isCharging
                    ? "充电中"
                    : (_targetPercent.Value <= 20 ? "电量偏低" : "剩余电量");

        // Subtle readability pill behind text when liquid crosses center so numbers stay crisp in both Light & Dark themes
        if (_targetPercent.HasValue && _displayPercent is > 28f and < 85f)
        {
            Color scrim = light
                ? Color.FromArgb(148, 255, 255, 255)
                : Color.FromArgb(135, 17, 19, 24);
            ds.FillRoundedRectangle(cx - 30f, cy - 17f, 60f, 34f, 10f, 10f, scrim);
        }

        using var numFmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = _targetPercent.HasValue ? 19f : 18f,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        using var subFmt = new CanvasTextFormat
        {
            FontFamily = "Microsoft YaHei UI",
            FontSize = 10.5f,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        Color numCol = _targetPercent.HasValue ? primaryTxt : mutedTxt;
        float numCenterX = _isCharging ? cx + 4.5f : cx;
        ds.DrawText(pctText, numCenterX, cy - 6.5f, numCol, numFmt);

        if (_isCharging)
        {
            float pulse = 0.78f + 0.22f * (0.5f + 0.5f * MathF.Sin(_boltPulsePhase));
            byte ba = (byte)(255 * pulse);
            var boltCol = Color.FromArgb(ba, primaryTxt.R, primaryTxt.G, primaryTxt.B);
            DrawMiniBolt(ds, sender, cx - 23f, cy - 12.5f, boltCol);
        }

        Color subCol = _isCharging
            ? (light ? Color.FromArgb(255, 21, 128, 61) : Color.FromArgb(255, 134, 239, 172))
            : (_isConnected && _targetPercent.HasValue && _targetPercent.Value <= 20)
                ? accent
                : (light ? Color.FromArgb(220, 55, 65, 81) : Color.FromArgb(220, 209, 213, 219));
        ds.DrawText(subText, cx, cy + 12.5f, subCol, subFmt);
    }

    private static CanvasGeometry BuildWaveGeometry(
        ICanvasResourceCreator creator,
        float startX, float endX, float bottomY,
        float baseY, float amplitude, float frequency, float phase)
    {
        using var pb = new CanvasPathBuilder(creator);
        const int steps = 36;
        float span = endX - startX;

        float firstY = baseY + MathF.Sin(startX * frequency + phase) * amplitude;
        pb.BeginFigure(startX, firstY);
        for (int i = 1; i <= steps; i++)
        {
            float x = startX + span * (i / (float)steps);
            float y = baseY + MathF.Sin(x * frequency + phase) * amplitude;
            pb.AddLine(x, y);
        }
        pb.AddLine(endX, bottomY);
        pb.AddLine(startX, bottomY);
        pb.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(pb);
    }

    private static CanvasGeometry BuildWaveLineGeometry(
        ICanvasResourceCreator creator,
        float startX, float endX,
        float baseY, float amplitude, float frequency, float phase)
    {
        using var pb = new CanvasPathBuilder(creator);
        const int steps = 36;
        float span = endX - startX;

        float firstY = baseY + MathF.Sin(startX * frequency + phase) * amplitude;
        pb.BeginFigure(startX, firstY);
        for (int i = 1; i <= steps; i++)
        {
            float x = startX + span * (i / (float)steps);
            float y = baseY + MathF.Sin(x * frequency + phase) * amplitude;
            pb.AddLine(x, y);
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static void DrawMiniBolt(CanvasDrawingSession ds, ICanvasResourceCreator creator, float x, float y, Color color)
    {
        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(x + 5.2f, y + 0.5f);
        pb.AddLine(x + 0.8f, y + 6.8f);
        pb.AddLine(x + 4.4f, y + 6.8f);
        pb.AddLine(x + 3.6f, y + 11.8f);
        pb.AddLine(x + 8.5f, y + 5.2f);
        pb.AddLine(x + 4.9f, y + 5.2f);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geom = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geom, color);
    }
}
