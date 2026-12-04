using System.Numerics;
using Mechrevo.Contracts;
using Mechrevo.Motion;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI;

namespace Mechrevo.Controls;

/// <summary>
/// Precision-Calibrated 11-Point Linear Fan Curve Editor (45°C–95°C, 5°C steps).
/// Exact coordinate alignment across temperature ticks, live temperature crosshair,
/// stepped 85°C (65%) / 90°C (80%) / 95°C (92%) safety floor polygon, and drag constraints.
/// </summary>
public sealed class FanCurveEditorControl : UserControl
{
    private const int VisibleCount = 11;
    private const float MinTempC = 45f;
    private const float MaxTempC = 95f;
    private const float TempSpanC = MaxTempC - MinTempC; // 50°C across 10 equal 5°C intervals

    private readonly CanvasAnimatedControl _canvas;
    private readonly int[] _visibleIndices = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
    private List<FanCurvePoint> _cpuPoints = new();
    private List<FanCurvePoint> _gpuPoints = new();
    private readonly float[] _displayDuties = new float[VisibleCount];
    private bool _displayInitialized;

    private int _dragIndex = -1;
    private int _hoverIndex = -1;
    private bool _editGpu;
    private bool _safetyFloor = true;
    private double _liveTempC = 55;
    private double _displayTempC = 55;
    private bool _isLightTheme;
    private bool _isInteractionLocked;
    private bool _isLoaded;

    // Magnetic 85°C+ safety rubber-band & spring state
    private float _rubberPullPx;
    private float _rubberVelocity;
    private float _dangerPulseAlpha;

    public event Action<List<FanCurvePoint>, bool>? CurveChanged;
    public event Action<List<FanCurvePoint>, bool>? CurveCommitted;
    public event Action? LockedInteractionAttempted;

    public bool IsInteractionLocked
    {
        get => _isInteractionLocked;
        set
        {
            if (_isInteractionLocked == value) return;
            _isInteractionLocked = value;
            if (value)
            {
                _dragIndex = -1;
                _hoverIndex = -1;
                _rubberPullPx = 0f;
            }
            _canvas.Opacity = value ? 0.58 : 1.0;
            _canvas.Invalidate();
        }
    }

    public bool EditGpu
    {
        get => _editGpu;
        set
        {
            if (_editGpu != value)
            {
                _editGpu = value;
                SyncTargetDutiesImmediate(smooth: true);
                WakeAnimation();
            }
        }
    }

    public bool SafetyFloorEnabled
    {
        get => _safetyFloor;
        set { _safetyFloor = value; WakeAnimation(); }
    }

    public double LiveTempC
    {
        get => _liveTempC;
        set
        {
            if (Math.Abs(_liveTempC - value) > 0.25)
            {
                _liveTempC = value;
                WakeAnimation();
            }
        }
    }

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set { _isLightTheme = value; WakeAnimation(); }
    }

    public bool ShowLabels { get; set; } = true;

    public FanCurveEditorControl()
    {
        _canvas = new CanvasAnimatedControl
        {
            MinHeight = 170,
            ClearColor = Colors.Transparent,
            TargetElapsedTime = TimeSpan.FromMilliseconds(16.6),
            Paused = true
        };
        _canvas.Update += OnUpdate;
        _canvas.Draw += OnDraw;
        _canvas.PointerPressed += OnPointerPressed;
        _canvas.PointerMoved += OnPointerMoved;
        _canvas.PointerReleased += OnPointerReleased;
        _canvas.PointerCaptureLost += (_, _) => { _dragIndex = -1; WakeAnimation(); };
        Loaded += (_, _) => { _isLoaded = true; WakeAnimation(); };
        Unloaded += (_, _) => { _isLoaded = false; _canvas.Paused = true; };
        Content = _canvas;
    }

    private void WakeAnimation()
    {
        if (_isLoaded) _canvas.Paused = false;
        _canvas.Invalidate();
    }

    public void SetCurves(IReadOnlyList<FanCurvePoint> cpu, IReadOnlyList<FanCurvePoint> gpu)
    {
        _cpuPoints = cpu.ToList();
        _gpuPoints = gpu.ToList();
        if (!_displayInitialized && _cpuPoints.Count >= VisibleCount)
        {
            SyncTargetDutiesImmediate(smooth: false);
            _displayInitialized = true;
        }
        WakeAnimation();
    }

    private void SyncTargetDutiesImmediate(bool smooth)
    {
        var active = _editGpu ? _gpuPoints : _cpuPoints;
        if (active.Count < VisibleCount) return;
        if (!smooth)
        {
            for (int i = 0; i < VisibleCount; i++)
                _displayDuties[i] = active[_visibleIndices[i]].DutyPercent;
        }
    }

    private static float GetNodeTempC(IReadOnlyList<FanCurvePoint> pts, int visIdx)
    {
        if (visIdx == 0) return MinTempC; // EC entry 0 (UpTemp=0, DownTemp=45) anchors at <=45°C
        int raw = pts[visIdx].UpTempC;
        return raw >= MinTempC && raw <= MaxTempC ? raw : (MinTempC + visIdx * 5f);
    }

    private static byte GetSafetyFloorDuty(float tempC)
    {
        if (tempC >= 95f) return 92;
        if (tempC >= 90f) return 80;
        if (tempC >= 85f) return 65;
        return 0;
    }

    private void OnUpdate(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        float dt = (float)Math.Clamp(args.Timing.ElapsedTime.TotalSeconds, 0.004, 0.05);
        _canvas.TargetElapsedTime = BezierMotionSystem.BatteryPowerDisciplineActive
            ? TimeSpan.FromMilliseconds(33.3)
            : TimeSpan.FromMilliseconds(16.6);

        bool anyMoving = _dragIndex >= 0;
        var active = _editGpu ? _gpuPoints : _cpuPoints;
        if (active.Count >= VisibleCount)
        {
            float alpha = BezierMotionSystem.DurationMultiplier > 1.5 ? 0.08f : 0.22f;
            for (int i = 0; i < VisibleCount; i++)
            {
                float target = active[_visibleIndices[i]].DutyPercent;
                float diff = target - _displayDuties[i];
                if (Math.Abs(diff) > 0.15f)
                {
                    _displayDuties[i] += diff * alpha;
                    anyMoving = true;
                }
                else
                {
                    _displayDuties[i] = target;
                }
            }
        }

        double tempDiff = _liveTempC - _displayTempC;
        if (Math.Abs(tempDiff) > 0.15)
        {
            _displayTempC += tempDiff * 0.14;
            anyMoving = true;
        }
        else
        {
            _displayTempC = _liveTempC;
        }

        if (_dragIndex < 0 && (Math.Abs(_rubberPullPx) > 0.05f || Math.Abs(_rubberVelocity) > 0.05f))
        {
            const float stiffness = 320f;
            const float damping = 22f;
            float accel = -stiffness * _rubberPullPx - damping * _rubberVelocity;
            _rubberVelocity += accel * dt;
            _rubberPullPx += _rubberVelocity * dt;
            if (Math.Abs(_rubberPullPx) < 0.08f && Math.Abs(_rubberVelocity) < 0.2f)
            {
                _rubberPullPx = 0f;
                _rubberVelocity = 0f;
            }
            else
            {
                anyMoving = true;
            }
        }

        if (_dangerPulseAlpha > 0.005f)
        {
            _dangerPulseAlpha = Math.Max(0f, _dangerPulseAlpha - dt * 2.1f);
            anyMoving = true;
        }

        if (!anyMoving)
            _canvas.Paused = true;
    }

    private (float L, float T, float W, float H) PlotRect(float width, float height)
    {
        float l = 46f, r = 22f, t = 18f, b = 26f;
        return (l, t, Math.Max(100f, width - l - r), Math.Max(80f, height - t - b));
    }

    private static float TempToX(double tempC, (float L, float T, float W, float H) p)
    {
        float norm = (float)Math.Clamp((tempC - MinTempC) / TempSpanC, 0.0, 1.0);
        return p.L + norm * p.W;
    }

    private static float DutyToY(float duty, (float L, float T, float W, float H) p)
        => p.T + (1f - Math.Clamp(duty, 0f, 100f) / 100f) * p.H;

    private Vector2 NodeToScreen(IReadOnlyList<FanCurvePoint> pts, int visIdx, float duty, (float L, float T, float W, float H) p)
    {
        float x = TempToX(GetNodeTempC(pts, visIdx), p);
        float y = DutyToY(duty, p);
        if (visIdx == _dragIndex && _rubberPullPx > 0.01f)
            y = Math.Min(p.T + p.H, y + _rubberPullPx);
        return new Vector2(x, y);
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        var bg = _isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24);
        ds.Clear(bg);
        float w = (float)sender.Size.Width, h = (float)sender.Size.Height;
        if (w < 80 || h < 60 || _cpuPoints.Count < VisibleCount) return;

        var p = PlotRect(w, h);
        var grid = _isLightTheme ? Color.FromArgb(18, 17, 24, 39) : Color.FromArgb(15, 255, 255, 255);
        var labelCol = _isLightTheme ? Color.FromArgb(220, 107, 114, 128) : Color.FromArgb(210, 156, 163, 175);
        var cpuCol = _isLightTheme ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166);
        var gpuCol = _isLightTheme ? Color.FromArgb(255, 2, 132, 199) : Color.FromArgb(255, 56, 189, 248);
        var dangerLine = _isLightTheme ? Color.FromArgb(215, 225, 29, 72) : Color.FromArgb(205, 244, 63, 94);

        using var yLabelFmt = new CanvasTextFormat
        {
            FontSize = 10.5f,
            FontFamily = "Cascadia Mono",
            HorizontalAlignment = CanvasHorizontalAlignment.Right,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        using var xLabelFmt = new CanvasTextFormat
        {
            FontSize = 10.5f,
            FontFamily = "Cascadia Mono",
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Top
        };
        using var tipFmt = new CanvasTextFormat
        {
            FontSize = 11f,
            FontFamily = "Cascadia Mono",
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        using var safetyFmt = new CanvasTextFormat
        {
            FontSize = 10.5f,
            FontFamily = "Microsoft YaHei UI",
            HorizontalAlignment = CanvasHorizontalAlignment.Right,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        // Exact Stepped Safety Floor Polygon (85°C: 65%, 90°C: 80%, 95°C: 92%)
        if (_safetyFloor)
        {
            float x85 = TempToX(85, p);
            float x90 = TempToX(90, p);
            float x95 = TempToX(95, p);
            float y65 = DutyToY(65, p);
            float y80 = DutyToY(80, p);
            float y92 = DutyToY(92, p);
            float yBot = p.T + p.H;

            byte fillA = (byte)Math.Clamp(22 + _dangerPulseAlpha * 42, 22, 70);
            using var safePb = new CanvasPathBuilder(sender);
            safePb.BeginFigure(x85, yBot);
            safePb.AddLine(x85, y65);
            safePb.AddLine(x90, y65);
            safePb.AddLine(x90, y80);
            safePb.AddLine(x95, y80);
            safePb.AddLine(x95, y92);
            safePb.AddLine(x95, yBot);
            safePb.EndFigure(CanvasFigureLoop.Closed);
            using var safeGeom = CanvasGeometry.CreatePath(safePb);
            ds.FillGeometry(safeGeom, Color.FromArgb(fillA, 244, 63, 94));

            using var dashStyle = new CanvasStrokeStyle { CustomDashStyle = new[] { 4f, 3f } };
            ds.DrawLine(x85, p.T, x85, yBot, dangerLine, 1.15f + _dangerPulseAlpha * 0.7f, dashStyle);
            ds.DrawLine(x85, y65, x90, y65, dangerLine, 1.1f, dashStyle);
            ds.DrawLine(x90, y65, x90, y80, dangerLine, 1.1f, dashStyle);
            ds.DrawLine(x90, y80, x95, y80, dangerLine, 1.1f, dashStyle);

            // Placed to the LEFT of x85 so it NEVER clips off the right canvas edge
            ds.DrawText("85°C 安全底线", new Rect(p.L, yBot - 20, Math.Max(20, x85 - p.L - 8), 16), dangerLine, safetyFmt);
        }

        // Horizontal Y-axis gridlines & right-aligned % ticks
        for (int pct = 0; pct <= 100; pct += 25)
        {
            float y = DutyToY(pct, p);
            ds.DrawLine(p.L, y, p.L + p.W, y, grid, 1f);
            ds.DrawText($"{pct}%", new Rect(0, y - 8, p.L - 8, 16), labelCol, yLabelFmt);
        }

        // Vertical X-axis gridlines & centered linear 45°..95° ticks
        for (int i = 0; i < VisibleCount; i++)
        {
            float tempC = GetNodeTempC(_cpuPoints, i);
            float x = TempToX(tempC, p);
            ds.DrawLine(x, p.T, x, p.T + p.H, grid, 1f);
            ds.DrawText($"{(int)tempC}°", new Rect(x - 18, p.T + p.H + 6, 36, 16), labelCol, xLabelFmt);
        }

        // Background dashed reference curve
        var otherPts = _editGpu ? _cpuPoints : _gpuPoints;
        if (otherPts.Count >= VisibleCount)
        {
            var otherDuties = Enumerable.Range(0, VisibleCount).Select(i => (float)otherPts[_visibleIndices[i]].DutyPercent).ToArray();
            DrawCurve(ds, sender, otherPts, otherDuties, _editGpu ? cpuCol : gpuCol, p, active: false);
        }

        // Active curve
        var activeList = _editGpu ? _gpuPoints : _cpuPoints;
        var activeCol = _editGpu ? gpuCol : cpuCol;
        DrawCurve(ds, sender, activeList, _displayDuties, activeCol, p, active: true);

        // Live Temperature Crosshair — exact same linear TempToX formula as grid & nodes!
        if (_displayTempC >= 20)
        {
            float liveX = TempToX(_displayTempC, p);
            using var liveDash = new CanvasStrokeStyle { CustomDashStyle = new[] { 3f, 3f } };
            var liveCol = _editGpu
                ? (_isLightTheme ? Color.FromArgb(190, 2, 132, 199) : Color.FromArgb(185, 56, 189, 248))
                : (_isLightTheme ? Color.FromArgb(190, 13, 148, 136) : Color.FromArgb(185, 20, 184, 166));
            ds.DrawLine(liveX, p.T, liveX, p.T + p.H, liveCol, 1.3f, liveDash);
        }

        // Draggable nodes
        for (int i = 0; i < VisibleCount; i++)
        {
            float tempC = GetNodeTempC(activeList, i);
            var pos = NodeToScreen(activeList, i, _displayDuties[i], p);
            bool hot = i == _dragIndex || i == _hoverIndex;
            var ringCol = (_safetyFloor && tempC >= 85f) ? dangerLine : activeCol;

            if (hot)
                ds.FillCircle(pos, 10.5f, Color.FromArgb(36, ringCol.R, ringCol.G, ringCol.B));
            ds.FillCircle(pos, hot ? 5.8f : 4.4f, bg);
            ds.DrawCircle(pos, hot ? 5.8f : 4.4f, ringCol, hot ? 2.4f : 2f);

            if (hot && activeList.Count >= VisibleCount)
            {
                var pt = activeList[_visibleIndices[i]];
                string tip = _rubberPullPx > 1f ? $"{(int)tempC}°C · 安全底线 {GetSafetyFloorDuty(tempC)}%" : $"{(int)tempC}°C · {pt.DutyPercent}%";
                float bw = _rubberPullPx > 1f ? 148f : 86f, bh = 21f;
                float bx = Math.Clamp(pos.X - bw / 2f, p.L, w - bw - 6f);
                float by = Math.Max(2f, pos.Y - 30f);
                ds.FillRoundedRectangle(bx, by, bw, bh, 4, 4, ringCol);
                ds.DrawText(tip, new Rect(bx, by, bw, bh), Colors.White, tipFmt);
            }
        }
    }

    private void DrawCurve(CanvasDrawingSession ds, ICanvasResourceCreator creator, IReadOnlyList<FanCurvePoint> pts, float[] duties, Color col, (float L, float T, float W, float H) p, bool active)
    {
        var screenPts = Enumerable.Range(0, VisibleCount).Select(i => NodeToScreen(pts, i, duties[i], p)).ToArray();

        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(screenPts[0]);
        for (int i = 0; i < screenPts.Length - 1; i++)
        {
            var p0 = screenPts[Math.Max(0, i - 1)];
            var p1 = screenPts[i];
            var p2 = screenPts[i + 1];
            var p3 = screenPts[Math.Min(screenPts.Length - 1, i + 2)];
            // Clamp control point Y to stay cleanly within [p.T, p.T+p.H] (prevents cubic overshoot outside axis!)
            var c1 = p1 + (p2 - p0) / 6f;
            var c2 = p2 - (p3 - p1) / 6f;
            c1.Y = Math.Clamp(c1.Y, p.T, p.T + p.H);
            c2.Y = Math.Clamp(c2.Y, p.T, p.T + p.H);
            pb.AddCubicBezier(c1, c2, p2);
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        using var strokeGeom = CanvasGeometry.CreatePath(pb);

        if (active)
        {
            using var fillPb = new CanvasPathBuilder(creator);
            fillPb.BeginFigure(screenPts[0]);
            for (int i = 0; i < screenPts.Length - 1; i++)
            {
                var p0 = screenPts[Math.Max(0, i - 1)];
                var p1 = screenPts[i];
                var p2 = screenPts[i + 1];
                var p3 = screenPts[Math.Min(screenPts.Length - 1, i + 2)];
                var c1 = p1 + (p2 - p0) / 6f;
                var c2 = p2 - (p3 - p1) / 6f;
                c1.Y = Math.Clamp(c1.Y, p.T, p.T + p.H);
                c2.Y = Math.Clamp(c2.Y, p.T, p.T + p.H);
                fillPb.AddCubicBezier(c1, c2, p2);
            }
            fillPb.AddLine(new Vector2(screenPts[^1].X, p.T + p.H));
            fillPb.AddLine(new Vector2(screenPts[0].X, p.T + p.H));
            fillPb.EndFigure(CanvasFigureLoop.Closed);
            using var fillGeom = CanvasGeometry.CreatePath(fillPb);
            ds.FillGeometry(fillGeom, Color.FromArgb(20, col.R, col.G, col.B));
            ds.DrawGeometry(strokeGeom, col, 2.2f);
        }
        else
        {
            using var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 4f, 4f } };
            ds.DrawGeometry(strokeGeom, Color.FromArgb(85, col.R, col.G, col.B), 1.3f, dash);
        }
    }

    private int HitTest(Point pt)
    {
        var list = _editGpu ? _gpuPoints : _cpuPoints;
        if (list.Count < VisibleCount) return -1;
        var p = PlotRect((float)_canvas.ActualWidth, (float)_canvas.ActualHeight);
        int best = -1;
        float bestD = 22f;
        for (int i = 0; i < VisibleCount; i++)
        {
            var sp = NodeToScreen(list, i, _displayDuties[i], p);
            float d = Vector2.Distance(sp, new Vector2((float)pt.X, (float)pt.Y));
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isInteractionLocked)
        {
            LockedInteractionAttempted?.Invoke();
            return;
        }
        var pos = e.GetCurrentPoint(_canvas).Position;
        int hit = HitTest(pos);
        if (hit >= 0)
        {
            _dragIndex = hit;
            _rubberPullPx = 0f;
            _rubberVelocity = 0f;
            _canvas.CapturePointer(e.Pointer);
            WakeAnimation();
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isInteractionLocked) return;
        var pos = e.GetCurrentPoint(_canvas).Position;
        if (_dragIndex >= 0)
        {
            var p = PlotRect((float)_canvas.ActualWidth, (float)_canvas.ActualHeight);
            double rawDuty = (1.0 - (pos.Y - p.T) / p.H) * 100.0;
            byte duty = (byte)Math.Clamp(Math.Round(rawDuty), 0, 100);
            var list = _editGpu ? _gpuPoints : _cpuPoints;
            if (list.Count < VisibleCount) return;

            int idx = _visibleIndices[_dragIndex];
            float nodeTemp = GetNodeTempC(list, _dragIndex);
            byte minFloor = _safetyFloor ? GetSafetyFloorDuty(nodeTemp) : (byte)0;

            if (_safetyFloor && minFloor > 0 && rawDuty < minFloor)
            {
                double deficit = minFloor - rawDuty;
                _rubberPullPx = (float)Math.Min(24.0, (deficit / 100.0) * p.H * 0.25);
                _dangerPulseAlpha = 1.0f;
                duty = minFloor;
            }
            else
            {
                _rubberPullPx = 0f;
            }

            list[idx] = list[idx] with { DutyPercent = duty };
            if (_safetyFloor)
            {
                for (int i = idx + 1; i < list.Count; i++)
                {
                    byte floorI = GetSafetyFloorDuty(list[i].UpTempC);
                    byte required = Math.Max(list[i - 1].DutyPercent, floorI);
                    if (list[i].DutyPercent < required) list[i] = list[i] with { DutyPercent = required };
                }
                for (int i = idx - 1; i >= 0; i--)
                {
                    byte floorI = i == 0 ? (byte)0 : GetSafetyFloorDuty(list[i].UpTempC);
                    byte clamped = Math.Max(floorI, Math.Min(list[i].DutyPercent, list[i + 1].DutyPercent));
                    list[i] = list[i] with { DutyPercent = clamped };
                }
            }

            for (int i = 0; i < VisibleCount; i++)
                _displayDuties[i] = list[_visibleIndices[i]].DutyPercent;

            WakeAnimation();
            CurveChanged?.Invoke(list.ToList(), _editGpu);
        }
        else
        {
            int nextHover = HitTest(pos);
            if (nextHover != _hoverIndex)
            {
                _hoverIndex = nextHover;
                _canvas.Invalidate();
            }
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragIndex >= 0)
        {
            var list = _editGpu ? _gpuPoints : _cpuPoints;
            _dragIndex = -1;
            _canvas.ReleasePointerCapture(e.Pointer);
            WakeAnimation();
            if (list.Count >= VisibleCount)
                CurveCommitted?.Invoke(list.ToList(), _editGpu);
        }
    }
}

/// <summary>
/// Full-Bleed Flat 102-Key Keyboard Preview — ALL 6 rows sum to exact 15.0u main + 0.35u gap + 4.0u numpad = 19.35u
/// so every single row aligns flush on both left and right edges!
/// </summary>
public sealed class SingleZoneKeyboardControl : UserControl
{
    private readonly CanvasAnimatedControl _canvas;
    private KeyboardLightingSettings _settings = new();
    private bool _onBattery;
    private bool _isLightTheme;
    private bool _isLoaded;

    private Color _prevColor = Color.FromArgb(255, 20, 184, 166);
    private Color _targetColor = Color.FromArgb(255, 20, 184, 166);
    private double _waveElapsed = 10.0;
    private const double WaveSweepDuration = 0.28;

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set { _isLightTheme = value; UpdatePauseState(); _canvas.Invalidate(); }
    }

    public bool ShowLabels { get; set; } = true;

    // Every row: Main block = 15.00u, Gap = 0.35u, Numpad = 4.00u -> Total = 19.35u exactly!
    private static readonly (string Label, float Width, float Gap)[][] Rows =
    {
        new[] { ("Esc",1f,0f),("F1",1f,0f),("F2",1f,0f),("F3",1f,0f),("F4",1f,0f),("F5",1f,0f),("F6",1f,0f),("F7",1f,0f),("F8",1f,0f),("F9",1f,0f),("F10",1f,0f),("F11",1f,0f),("F12",1f,0f),("Prt",1f,0f),("Del",1f,0f),("Hm",1f,0.35f),("End",1f,0f),("PU",1f,0f),("PD",1f,0f) },
        new[] { ("~",1f,0f),("1",1f,0f),("2",1f,0f),("3",1f,0f),("4",1f,0f),("5",1f,0f),("6",1f,0f),("7",1f,0f),("8",1f,0f),("9",1f,0f),("0",1f,0f),("-",1f,0f),("=",1f,0f),("Bksp",2f,0f),("Num",1f,0.35f),("/",1f,0f),("*",1f,0f),("-",1f,0f) },
        new[] { ("Tab",1.5f,0f),("Q",1f,0f),("W",1f,0f),("E",1f,0f),("R",1f,0f),("T",1f,0f),("Y",1f,0f),("U",1f,0f),("I",1f,0f),("O",1f,0f),("P",1f,0f),("[",1f,0f),("]",1f,0f),("\\",1.5f,0f),("7",1f,0.35f),("8",1f,0f),("9",1f,0f),("+",1f,0f) },
        new[] { ("Caps",1.75f,0f),("A",1f,0f),("S",1f,0f),("D",1f,0f),("F",1f,0f),("G",1f,0f),("H",1f,0f),("J",1f,0f),("K",1f,0f),("L",1f,0f),(";",1f,0f),("'",1f,0f),("Enter",2.25f,0f),("4",1f,0.35f),("5",1f,0f),("6",1f,0f),("+",1f,0f) },
        new[] { ("Shift",2.25f,0f),("Z",1f,0f),("X",1f,0f),("C",1f,0f),("V",1f,0f),("B",1f,0f),("N",1f,0f),("M",1f,0f),(",",1f,0f),(".",1f,0f),("/",1f,0f),("Shift",1.75f,0f),("↑",1f,0f),("1",1f,0.35f),("2",1f,0f),("3",1f,0f),("Ent",1f,0f) },
        new[] { ("Ctrl",1.25f,0f),("Fn",1f,0f),("Win",1f,0f),("Alt",1f,0f),("MECHREVO",5.75f,0f),("Alt",1f,0f),("Ctrl",1f,0f),("←",1f,0f),("↓",1f,0f),("→",1f,0f),("0",2f,0.35f),(".",1f,0f),("Ent",1f,0f) }
    };

    public SingleZoneKeyboardControl()
    {
        _canvas = new CanvasAnimatedControl
        {
            MinHeight = 84,
            ClearColor = Colors.Transparent,
            TargetElapsedTime = TimeSpan.FromMilliseconds(16.6),
            Paused = true
        };
        _canvas.Update += (_, args) =>
        {
            double dt = args.Timing.ElapsedTime.TotalSeconds / Math.Max(0.25, BezierMotionSystem.DurationMultiplier);
            if (_waveElapsed < WaveSweepDuration + 0.35)
                _waveElapsed += dt;
            if (!NeedsContinuousLoop())
                _canvas.Paused = true;
        };
        _canvas.Draw += OnDraw;
        Unloaded += (_, _) => { _isLoaded = false; _canvas.Paused = true; };
        Loaded += (_, _) => { _isLoaded = true; UpdatePauseState(); _canvas.Invalidate(); };
        Content = _canvas;
    }

    private bool NeedsContinuousLoop()
    {
        int level = _onBattery ? _settings.DcBrightnessLevel : _settings.AcBrightnessLevel;
        bool dynamicMode = _settings.PowerOn && level > 0 &&
            (_settings.Effect == KeyboardEffectMode.Breathing ||
             _settings.Effect == KeyboardEffectMode.Rainbow ||
             _settings.Effect == KeyboardEffectMode.ManualCycle);
        bool sweeping = _waveElapsed < WaveSweepDuration + 0.22;
        return dynamicMode || sweeping;
    }

    private void UpdatePauseState()
    {
        _canvas.Paused = !(_isLoaded && NeedsContinuousLoop());
    }

    public void UpdateLighting(KeyboardLightingSettings settings, bool onBattery)
    {
        var nextCol = Color.FromArgb(255, settings.Red, settings.Green, settings.Blue);
        if (nextCol != _targetColor)
        {
            _prevColor = _targetColor;
            _targetColor = nextCol;
            _waveElapsed = 0.0;
        }
        _settings = settings;
        _onBattery = onBattery;
        _canvas.TargetElapsedTime = BezierMotionSystem.BatteryPowerDisciplineActive
            ? TimeSpan.FromMilliseconds(33.3)
            : TimeSpan.FromMilliseconds(16.6);
        UpdatePauseState();
        _canvas.Invalidate();
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        ds.Clear(_isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24));
        float w = (float)sender.Size.Width, h = (float)sender.Size.Height;
        if (w < 100 || h < 70) return;

        double t = args.Timing.TotalTime.TotalSeconds;
        int level = _onBattery ? _settings.DcBrightnessLevel : _settings.AcBrightnessLevel;
        double intensity = _settings.PowerOn ? (level / 4.0) : 0.0;
        bool dynamicRainbow = _settings.PowerOn && level > 0 && (_settings.Effect == KeyboardEffectMode.Rainbow || _settings.Effect == KeyboardEffectMode.ManualCycle);

        if (_settings.PowerOn && level > 0 && _settings.Effect == KeyboardEffectMode.Breathing)
            intensity *= 0.24 + 0.76 * (0.5 + 0.5 * Math.Sin(t * 2.1));

        // Dark: matte carbon deck | Light: anodized brushed silver-aluminum C-deck
        var stageBg = _isLightTheme ? Color.FromArgb(255, 232, 236, 243) : Color.FromArgb(255, 13, 16, 21);
        ds.FillRectangle(0, 0, w, h, stageBg);

        float padX = h < 140 ? 18f : 32f;
        float padY = h < 140 ? 10f : 16f;
        float gap = h < 140 ? 2.6f : 4f;
        float usableW = Math.Min(w - padX * 2, h < 140 ? w - padX * 2 : 840f);
        // Exact pitch math: total width = 19.35 * pitch - gap => pitch = (usableW + gap) / 19.35
        float pitch = (usableW + gap) / 19.35f;
        float startX = (w - usableW) / 2f;
        float keyH = Math.Max(7f, Math.Min(30f, (h - padY * 2 - 5f * gap) / 6f));
        float startY = (h - (6f * keyH + 5f * gap)) / 2f;
        bool drawLabels = ShowLabels && keyH >= 14f;

        if (_isLightTheme)
        {
            float trayPad = h < 140 ? 6f : 10f;
            float trayH = 6f * keyH + 5f * gap;
            ds.FillRoundedRectangle(startX - trayPad, startY - trayPad, usableW + trayPad * 2, trayH + trayPad * 2, 5, 5, Color.FromArgb(255, 222, 227, 236));
            ds.DrawRoundedRectangle(startX - trayPad, startY - trayPad, usableW + trayPad * 2, trayH + trayPad * 2, 5, 5, Color.FromArgb(255, 203, 213, 225), 1f);
        }

        using var fmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = Math.Max(8f, Math.Min(10f, keyH * 0.34f)),
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        var keycapFill = _isLightTheme ? Color.FromArgb(255, 248, 250, 252) : Color.FromArgb(255, 23, 27, 34);
        var offStroke = _isLightTheme ? Color.FromArgb(255, 203, 213, 225) : Color.FromArgb(115, 51, 58, 70);
        var offText = _isLightTheme ? Color.FromArgb(200, 100, 116, 139) : Color.FromArgb(100, 107, 114, 128);

        for (int row = 0; row < Rows.Length; row++)
        {
            float x = startX;
            float y = startY + row * (keyH + gap);
            foreach (var (lbl, kw, kgap) in Rows[row])
            {
                if (kgap > 0) x += kgap * pitch;
                float rectW = kw * pitch - gap;
                float normX = Math.Clamp((x - startX) / Math.Max(1f, usableW), 0f, 1f);

                byte r, g, b;
                if (dynamicRainbow && _settings.Effect == KeyboardEffectMode.Rainbow)
                    (r, g, b) = HsvToRgb((t * 52.0 + normX * 140.0) % 360.0, 0.80, 1.0);
                else if (dynamicRainbow && _settings.Effect == KeyboardEffectMode.ManualCycle)
                    (r, g, b) = HsvToRgb((Math.Floor(t / Math.Max(1, _settings.ManualIntervalSeconds)) * 60.0) % 360.0, 0.78, 1.0);
                else
                {
                    double keyDelay = normX * 0.16;
                    double prog = Math.Clamp((_waveElapsed - keyDelay) / WaveSweepDuration, 0.0, 1.0);
                    double eased = 1.0 - Math.Pow(1.0 - prog, 3.0);
                    r = (byte)(_prevColor.R + (_targetColor.R - _prevColor.R) * eased);
                    g = (byte)(_prevColor.G + (_targetColor.G - _prevColor.G) * eased);
                    b = (byte)(_prevColor.B + (_targetColor.B - _prevColor.B) * eased);
                }

                // In Light mode, preserve contrast for ultra-bright / near-white RGB hues on pearl keycaps
                byte dr = r, dg = g, db = b;
                if (_isLightTheme && (0.299 * r + 0.587 * g + 0.114 * b) > 190)
                {
                    dr = (byte)(r * 0.56);
                    dg = (byte)(g * 0.58);
                    db = (byte)(b * 0.64);
                }

                var stroke = intensity > 0.02
                    ? Color.FromArgb((byte)Math.Clamp((_isLightTheme ? 105 : 85) + 145 * intensity, 45, 240), dr, dg, db)
                    : offStroke;
                var textCol = intensity > 0.02
                    ? Color.FromArgb((byte)Math.Clamp((_isLightTheme ? 145 : 120) + 110 * intensity, 90, 245), dr, dg, db)
                    : offText;

                float rad = drawLabels ? 3.5f : 2f;
                ds.FillRoundedRectangle(x, y, rectW, keyH, rad, rad, keycapFill);
                ds.DrawRoundedRectangle(x, y, rectW, keyH, rad, rad, stroke, drawLabels ? 1.1f : 0.85f);
                if (drawLabels) ds.DrawText(lbl, new Rect(x, y, rectW, keyH), textCol, fmt);
                x += kw * pitch;
            }
        }
    }

    private static (byte R, byte G, byte B) HsvToRgb(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs((h / 60.0) % 2 - 1)), m = v - c;
        (double r1, double g1, double b1) = h switch
        {
            < 60  => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _     => (c, 0.0, x)
        };
        return ((byte)((r1 + m) * 255), (byte)((g1 + m) * 255), (byte)((b1 + m) * 255));
    }
}

/// <summary>
/// Full-bleed flat real-time CPU &amp; GPU temperature scope with exact 35°C–95°C scale ticks.
/// Zero fake sine-wave seed data: plots only real hardware telemetry samples.
/// </summary>
public sealed class TelemetryOscilloscopeControl : UserControl
{
    private readonly CanvasControl _canvas;
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _gpuHistory = new();
    private const int MaxSamples = 48;
    private const double MinTemp = 35.0;
    private const double MaxTemp = 95.0;
    private bool _isLightTheme;

    public bool IsLightTheme { get => _isLightTheme; set { _isLightTheme = value; _canvas.Invalidate(); } }

    public TelemetryOscilloscopeControl()
    {
        _canvas = new CanvasControl { MinHeight = 70 };
        _canvas.Draw += OnDraw;
        Content = _canvas;
    }

    public void PushSample(double cpuVal, double gpuVal)
    {
        if (cpuVal < 5 && gpuVal < 5) return;
        double safeCpu = cpuVal >= 5 ? cpuVal : gpuVal;
        double safeGpu = gpuVal >= 5 ? gpuVal : cpuVal;
        if (_cpuHistory.Count == 0)
        {
            // Seed two initial points at the exact first real reading so a flat baseline renders immediately
            _cpuHistory.Enqueue(safeCpu);
            _gpuHistory.Enqueue(safeGpu);
        }
        _cpuHistory.Enqueue(safeCpu);
        _gpuHistory.Enqueue(safeGpu);
        while (_cpuHistory.Count > MaxSamples) _cpuHistory.Dequeue();
        while (_gpuHistory.Count > MaxSamples) _gpuHistory.Dequeue();
        _canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w < 48 || h < 28) return;

        var bg = _isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24);
        var grid = _isLightTheme ? Color.FromArgb(18, 17, 24, 39) : Color.FromArgb(15, 255, 255, 255);
        var labelCol = _isLightTheme ? Color.FromArgb(200, 107, 114, 128) : Color.FromArgb(190, 156, 163, 175);
        ds.FillRectangle(0, 0, w, h, bg);

        float padL = 32f, padR = 6f, padT = 8f, padB = 8f;
        float plotW = Math.Max(20f, w - padL - padR);
        float plotH = Math.Max(16f, h - padT - padB);

        using var tickFmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 9.5f,
            HorizontalAlignment = CanvasHorizontalAlignment.Right,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        int[] ticks = { 95, 65, 35 };
        foreach (int deg in ticks)
        {
            float norm = (float)((deg - MinTemp) / (MaxTemp - MinTemp));
            float y = padT + (1f - norm) * plotH;
            ds.DrawLine(padL, y, padL + plotW, y, grid, 1f);
            ds.DrawText($"{deg}°", new Rect(0, y - 7, padL - 5, 14), labelCol, tickFmt);
        }

        var cpuCol = _isLightTheme ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166);
        var gpuCol = _isLightTheme ? Color.FromArgb(255, 2, 132, 199) : Color.FromArgb(255, 56, 189, 248);

        DrawSeries(ds, sender, _cpuHistory.ToArray(), cpuCol, padL, padT, plotW, plotH, fill: true);
        DrawSeries(ds, sender, _gpuHistory.ToArray(), gpuCol, padL, padT, plotW, plotH, fill: false);
    }

    private static void DrawSeries(CanvasDrawingSession ds, ICanvasResourceCreator creator, double[] vals, Color col, float padL, float padT, float plotW, float plotH, bool fill)
    {
        if (vals.Length < 2) return;
        float yBottom = padT + plotH;
        using var pb = new CanvasPathBuilder(creator);
        for (int i = 0; i < vals.Length; i++)
        {
            float x = padL + (i / (float)(vals.Length - 1)) * plotW;
            float norm = (float)Math.Clamp((vals[i] - MinTemp) / (MaxTemp - MinTemp), 0.0, 1.0);
            float y = padT + (1f - norm) * plotH;
            if (i == 0) pb.BeginFigure(x, y); else pb.AddLine(x, y);
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        using var geom = CanvasGeometry.CreatePath(pb);

        if (fill)
        {
            using var fpb = new CanvasPathBuilder(creator);
            for (int i = 0; i < vals.Length; i++)
            {
                float x = padL + (i / (float)(vals.Length - 1)) * plotW;
                float norm = (float)Math.Clamp((vals[i] - MinTemp) / (MaxTemp - MinTemp), 0.0, 1.0);
                float y = padT + (1f - norm) * plotH;
                if (i == 0) fpb.BeginFigure(x, y); else fpb.AddLine(x, y);
            }
            fpb.AddLine(padL + plotW, yBottom);
            fpb.AddLine(padL, yBottom);
            fpb.EndFigure(CanvasFigureLoop.Closed);
            using var fillGeom = CanvasGeometry.CreatePath(fpb);
            ds.FillGeometry(fillGeom, Color.FromArgb(20, col.R, col.G, col.B));
        }

        ds.DrawGeometry(geom, col, 1.9f);
    }
}

/// <summary>
/// Clean flat minimalist circular ring gauge with calibrated inner typography centering.
/// </summary>
public sealed class ThermalRingGaugeControl : UserControl
{
    private readonly CanvasAnimatedControl _canvas;
    private double _targetProgress = 0.6;
    private double _displayProgress = 0.6;
    private string _centerValue = "—";
    private string _subLabel = "处理器";
    private Color _accentColor = Color.FromArgb(255, 20, 184, 166);
    private bool _isLightTheme;
    private bool _isLoaded;

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set { _isLightTheme = value; _canvas.Invalidate(); }
    }

    public bool ShowLabels { get; set; } = true;

    public ThermalRingGaugeControl()
    {
        _canvas = new CanvasAnimatedControl
        {
            Width = 68,
            Height = 68,
            ClearColor = Colors.Transparent,
            TargetElapsedTime = TimeSpan.FromMilliseconds(33.3),
            Paused = true
        };
        _canvas.Update += (_, _) =>
        {
            double diff = _targetProgress - _displayProgress;
            if (Math.Abs(diff) > 0.002)
            {
                double alpha = BezierMotionSystem.DurationMultiplier > 1.5 ? 0.08 : 0.22;
                _displayProgress += diff * alpha;
            }
            else
            {
                _displayProgress = _targetProgress;
                _canvas.Paused = true;
            }
            var desired = BezierMotionSystem.BatteryPowerDisciplineActive
                ? TimeSpan.FromMilliseconds(50.0)
                : TimeSpan.FromMilliseconds(33.3);
            if (_canvas.TargetElapsedTime != desired)
                _canvas.TargetElapsedTime = desired;
        };
        _canvas.Draw += OnDraw;
        Unloaded += (_, _) => { _isLoaded = false; _canvas.Paused = true; };
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            if (Math.Abs(_targetProgress - _displayProgress) > 0.002) _canvas.Paused = false;
            _canvas.Invalidate();
        };
        Content = _canvas;
    }

    public void SetGauge(double progress01, string centerValue, string subLabel, Color accent, double size = 68)
    {
        _targetProgress = Math.Clamp(progress01, 0.02, 1.0);
        _centerValue = centerValue;
        _subLabel = subLabel;
        _accentColor = accent;
        if (Math.Abs(_canvas.Width - size) > 1) { _canvas.Width = size; _canvas.Height = size; }
        if (_isLoaded && Math.Abs(_targetProgress - _displayProgress) > 0.002)
            _canvas.Paused = false;
        _canvas.Invalidate();
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        ds.Clear(_isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24));
        float w = (float)sender.Size.Width, h = (float)sender.Size.Height;
        if (w < 24 || h < 24) return;
        float cx = w / 2f, cy = h / 2f;
        float stroke = w >= 96 ? 5.2f : 4.2f;
        float radius = (Math.Min(w, h) - stroke * 2f - 2f) / 2f;

        var trackCol = _isLightTheme ? Color.FromArgb(255, 229, 231, 235) : Color.FromArgb(255, 38, 44, 55);
        ds.DrawCircle(cx, cy, radius, trackCol, stroke);

        float startAngle = -MathF.PI / 2f;
        float sweep = (float)(Math.Clamp(_displayProgress, 0.01, 0.999) * MathF.PI * 2f);
        using var pb = new CanvasPathBuilder(sender);
        pb.BeginFigure(cx + radius * MathF.Cos(startAngle), cy + radius * MathF.Sin(startAngle));
        pb.AddArc(new Vector2(cx, cy), radius, radius, startAngle, sweep);
        pb.EndFigure(CanvasFigureLoop.Open);
        using var arcGeom = CanvasGeometry.CreatePath(pb);

        using var capStyle = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
        ds.DrawGeometry(arcGeom, _accentColor, stroke, capStyle);

        var primaryText = _isLightTheme ? Color.FromArgb(255, 17, 24, 39) : Color.FromArgb(255, 243, 244, 246);
        var mutedText = Color.FromArgb(255, 107, 114, 128);

        float valSize = w >= 96 ? 21f : (w >= 72 ? 15.5f : 14.5f);
        float lblSize = w >= 96 ? 11f : 9.2f;
        using var valFmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = valSize,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        using var lblFmt = new CanvasTextFormat
        {
            FontFamily = "Microsoft YaHei UI",
            FontSize = lblSize,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        float innerPad = stroke + 4f;
        float textW = Math.Max(20f, w - innerPad * 2f);
        ds.DrawText(_centerValue, new Rect(innerPad, cy - w * 0.21f, textW, w * 0.25f), primaryText, valFmt);
        ds.DrawText(_subLabel, new Rect(innerPad, cy + w * 0.05f, textW, w * 0.19f), mutedText, lblFmt);
    }
}

/// <summary>
/// Minimalist Lucide-style Fan Rotor with continuous angular momentum physics.
/// </summary>
public sealed class TurbineFanSpinnerControl : UserControl
{
    private readonly CanvasAnimatedControl _canvas;
    private float _angleRad;
    private double _targetRpm = 0;
    private double _displayRpm = 0;
    private Color _bladeColor = Color.FromArgb(255, 20, 184, 166);
    private bool _isLightTheme;
    private bool _isLoaded;

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set { _isLightTheme = value; _canvas.Invalidate(); }
    }

    public TurbineFanSpinnerControl()
    {
        _canvas = new CanvasAnimatedControl
        {
            Width = 24,
            Height = 24,
            ClearColor = Colors.Transparent,
            TargetElapsedTime = TimeSpan.FromMilliseconds(16.6),
            Paused = true
        };
        _canvas.Update += (_, args) =>
        {
            float dt = (float)Math.Clamp(args.Timing.ElapsedTime.TotalSeconds, 0.004, 0.05);
            double tau = BezierMotionSystem.DurationMultiplier > 1.5 ? 1.4 : 0.42;
            double blend = 1.0 - Math.Exp(-dt / tau);
            _displayRpm += (_targetRpm - _displayRpm) * blend;

            if (_targetRpm <= 0.5 && _displayRpm < 12.0)
            {
                _displayRpm = 0.0;
                _canvas.Paused = true;
                return;
            }

            double speedScale = BezierMotionSystem.DurationMultiplier > 1.5 ? 0.35 : 1.0;
            float omega = (float)((_displayRpm / 1400.0) * Math.PI * 0.92 * speedScale);
            _angleRad = (_angleRad + omega * dt) % (MathF.PI * 2f);
        };
        _canvas.Draw += OnDraw;
        Unloaded += (_, _) => { _isLoaded = false; _canvas.Paused = true; };
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            if (_targetRpm > 0.5 || _displayRpm > 12.0) _canvas.Paused = false;
            _canvas.Invalidate();
        };
        Content = _canvas;
    }

    public void SetTelemetry(int rpm, Color accent)
    {
        _targetRpm = Math.Clamp(rpm, 0, 6200);
        _bladeColor = accent;
        if (_isLoaded && (_targetRpm > 0.5 || _displayRpm > 12.0))
            _canvas.Paused = false;
        _canvas.Invalidate();
    }

    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        ds.Clear(_isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24));
        float w = (float)sender.Size.Width, h = (float)sender.Size.Height;
        float cx = w / 2f, cy = h / 2f, r = Math.Min(w, h) * 0.42f;

        ds.Transform = Matrix3x2.CreateRotation(_angleRad, new Vector2(cx, cy));
        using var cap = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };

        for (int i = 0; i < 4; i++)
        {
            float a = i * (MathF.PI / 2f);
            float aMid = a + 0.52f;
            float aEnd = a + 1.18f;
            using var pb = new CanvasPathBuilder(sender);
            pb.BeginFigure(cx + 2.2f * MathF.Cos(a), cy + 2.2f * MathF.Sin(a));
            pb.AddQuadraticBezier(
                new Vector2(cx + r * 1.15f * MathF.Cos(aMid), cy + r * 1.15f * MathF.Sin(aMid)),
                new Vector2(cx + r * 0.72f * MathF.Cos(aEnd), cy + r * 0.72f * MathF.Sin(aEnd)));
            pb.AddLine(cx + 2.2f * MathF.Cos(aEnd + 0.2f), cy + 2.2f * MathF.Sin(aEnd + 0.2f));
            pb.EndFigure(CanvasFigureLoop.Open);
            using var geom = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(geom, _bladeColor, 1.7f, cap);
        }
        ds.Transform = Matrix3x2.Identity;
        ds.DrawCircle(cx, cy, 2.0f, _bladeColor, 1.6f);
    }
}

/// <summary>
/// Clean flat miniature fan safety curve using the EXACT same 11-point (45°C–95°C) linear coordinate system
/// and stepped 85°C (65%) / 90°C (80%) / 95°C (92%) safety polygon as FanCurveEditorControl.
/// </summary>
public sealed class MiniSafetyCurveControl : UserControl
{
    private readonly CanvasControl _canvas;
    private List<FanCurvePoint> _points = new();
    private bool _isLightTheme;

    public bool IsLightTheme { get => _isLightTheme; set { _isLightTheme = value; _canvas.Invalidate(); } }

    public MiniSafetyCurveControl()
    {
        _canvas = new CanvasControl { Height = 36, MinWidth = 140 };
        _canvas.Draw += OnDraw;
        Content = _canvas;
    }

    public void SetCurve(IReadOnlyList<FanCurvePoint> pts)
    {
        _points = pts.Take(11).ToList();
        _canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w < 40 || h < 20 || _points.Count < 11) return;

        var bg = _isLightTheme ? Colors.White : Color.FromArgb(255, 17, 19, 24);
        ds.FillRectangle(0, 0, w, h, bg);

        var accent = _isLightTheme ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166);
        var danger = _isLightTheme ? Color.FromArgb(170, 225, 29, 72) : Color.FromArgb(160, 244, 63, 94);

        float padX = 4f, padY = 4f;
        float plotW = w - padX * 2f;
        float plotH = h - padY * 2f;

        float X(float tempC) => padX + Math.Clamp((tempC - 45f) / 50f, 0f, 1f) * plotW;
        float Y(float duty) => padY + (1f - Math.Clamp(duty, 0f, 100f) / 100f) * plotH;

        // Exact stepped safety floor zone (85°C = 80% X, 90°C = 90% X, 95°C = 100% X)
        float x85 = X(85), x90 = X(90), x95 = X(95);
        float y65 = Y(65), y80 = Y(80), y92 = Y(92), yBot = padY + plotH;
        using var spb = new CanvasPathBuilder(sender);
        spb.BeginFigure(x85, yBot);
        spb.AddLine(x85, y65);
        spb.AddLine(x90, y65);
        spb.AddLine(x90, y80);
        spb.AddLine(x95, y80);
        spb.AddLine(x95, y92);
        spb.AddLine(x95, yBot);
        spb.EndFigure(CanvasFigureLoop.Closed);
        using var safeGeom = CanvasGeometry.CreatePath(spb);
        ds.FillGeometry(safeGeom, Color.FromArgb(28, 244, 63, 94));
        using var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 3f, 2f } };
        ds.DrawLine(x85, padY, x85, yBot, danger, 1f, dash);

        using var pb = new CanvasPathBuilder(sender);
        Vector2 dot85 = default;
        for (int i = 0; i < 11; i++)
        {
            float tempC = i == 0 ? 45f : _points[i].UpTempC;
            float x = X(tempC);
            float y = Y(_points[i].DutyPercent);
            if (i == 0) pb.BeginFigure(x, y); else pb.AddLine(x, y);
            if (i == 8) dot85 = new Vector2(x, y);
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        using var geom = CanvasGeometry.CreatePath(pb);
        using var cap = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
        ds.DrawGeometry(geom, accent, 2f, cap);

        ds.FillCircle(dot85, 3.0f, bg);
        ds.DrawCircle(dot85, 3.0f, danger, 1.6f);
    }
}

/// <summary>
/// Real-time reactive Win2D display color calibration canvas (spectrum + 16-step grayscale ramp + ColorChecker swatches)
/// responding instantaneously to Kelvin, Vibrance, Contrast, Gamma, and RGB channel gains with zero idle GPU cost.
/// </summary>
public sealed class ColorCalibrationCanvasControl : UserControl
{
    private readonly CanvasControl _canvas;
    private bool _isLightTheme;
    private string _modeTitle = "标准";
    private string _panelSummary = "sRGB / 硬件伽马曲线";
    private int _kelvin = 6500;
    private double _vibrance = 1.0;
    private double _contrast = 1.0;
    private double _gamma = 1.0;
    private double _redGain = 128.0;
    private double _greenGain = 128.0;
    private double _blueGain = 128.0;
    private bool _featureEnabled = true;

    private static readonly (byte R, byte G, byte B)[] ReferenceSwatches =
    {
        (194, 150, 130), (98, 122, 157), (87, 108, 67), (133, 128, 177),
        (103, 189, 170), (214, 126, 44), (220, 56, 72), (56, 152, 224)
    };

    public bool IsLightTheme
    {
        get => _isLightTheme;
        set { _isLightTheme = value; _canvas.Invalidate(); }
    }

    public ColorCalibrationCanvasControl()
    {
        _canvas = new CanvasControl { MinHeight = 128 };
        _canvas.Draw += OnDraw;
        Content = _canvas;
    }

    public void SetCalibration(
        string modeTitle,
        string panelSummary,
        int kelvin,
        double vibrance,
        double contrast,
        double gamma,
        double redGain,
        double greenGain,
        double blueGain,
        bool featureEnabled)
    {
        _modeTitle = modeTitle;
        _panelSummary = panelSummary;
        _kelvin = Math.Clamp(kelvin, 4000, 9500);
        _vibrance = Math.Clamp(vibrance, 0.5, 1.8);
        _contrast = Math.Clamp(contrast, 0.5, 1.6);
        _gamma = Math.Clamp(gamma, 0.5, 1.8);
        _redGain = Math.Clamp(redGain, 50.0, 200.0);
        _greenGain = Math.Clamp(greenGain, 50.0, 200.0);
        _blueGain = Math.Clamp(blueGain, 50.0, 200.0);
        _featureEnabled = featureEnabled;
        _canvas.Invalidate();
    }

    private Color TransformRgb(double r, double g, double b)
    {
        if (!_featureEnabled)
            return Color.FromArgb(255, (byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));

        double tNorm = (_kelvin - 6500.0) / 3000.0;
        double kR = tNorm < 0 ? 1.0 : 1.0 - tNorm * 0.22;
        double kG = 1.0 - Math.Abs(tNorm) * 0.05;
        double kB = tNorm > 0 ? 1.0 : 1.0 + tNorm * 0.30;

        double invGamma = 1.0 / Math.Max(0.4, _gamma);
        double rr = Math.Pow(Math.Clamp(r / 255.0, 0.0, 1.0), invGamma);
        double gg = Math.Pow(Math.Clamp(g / 255.0, 0.0, 1.0), invGamma);
        double bb = Math.Pow(Math.Clamp(b / 255.0, 0.0, 1.0), invGamma);

        rr = (rr - 0.5) * _contrast + 0.5;
        gg = (gg - 0.5) * _contrast + 0.5;
        bb = (bb - 0.5) * _contrast + 0.5;

        double luma = 0.2126 * rr + 0.7152 * gg + 0.0722 * bb;
        rr = luma + (rr - luma) * _vibrance;
        gg = luma + (gg - luma) * _vibrance;
        bb = luma + (bb - luma) * _vibrance;

        rr *= kR * (_redGain / 128.0);
        gg *= kG * (_greenGain / 128.0);
        bb *= kB * (_blueGain / 128.0);

        return Color.FromArgb(
            255,
            (byte)Math.Round(Math.Clamp(rr, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(gg, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(bb, 0.0, 1.0) * 255.0));
    }

    private static (double R, double G, double B) HslToRgb(double hDeg, double s, double l)
    {
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(((hDeg / 60.0) % 2.0) - 1.0));
        double m = l - c / 2.0;
        (double r, double g, double b) = hDeg switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return ((r + m) * 255.0, (g + m) * 255.0, (b + m) * 255.0);
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w < 160 || h < 80) return;

        var surfaceBg = _isLightTheme ? Color.FromArgb(255, 250, 251, 253) : Color.FromArgb(255, 19, 22, 28);
        var hairline = _isLightTheme ? Color.FromArgb(255, 229, 231, 235) : Color.FromArgb(255, 35, 40, 51);
        var primary = _isLightTheme ? Color.FromArgb(255, 17, 24, 39) : Color.FromArgb(255, 243, 244, 246);
        var muted = Color.FromArgb(255, 107, 114, 128);
        var accent = _isLightTheme ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166);

        ds.FillRectangle(0, 0, w, h, surfaceBg);

        float metaW = Math.Clamp(w * 0.28f, 210f, 290f);
        ds.DrawLine(metaW, 0, metaW, h, hairline, 1f);

        using var titleFmt = new CanvasTextFormat
        {
            FontFamily = "Segoe UI Variable Text",
            FontSize = 13.5f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = CanvasVerticalAlignment.Top
        };
        using var heroFmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 27f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };
        using var monoFmt = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 10.5f,
            VerticalAlignment = CanvasVerticalAlignment.Center
        };

        float padL = 24f;
        ds.DrawText(_featureEnabled ? _modeTitle : $"{_modeTitle} · 已停用", new Rect(padL, 14, metaW - padL - 12, 20), primary, titleFmt);
        ds.DrawText($"{_kelvin}K", new Rect(padL, 34, metaW - padL - 12, 36), _featureEnabled ? accent : muted, heroFmt);
        ds.DrawText(_panelSummary, new Rect(padL, 74, metaW - padL - 12, 16), muted, monoFmt);

        // Live white-point swatch + numeric telemetry
        var wpCol = TransformRgb(245, 245, 245);
        ds.FillRectangle(padL, h - 28, 12, 12, wpCol);
        ds.DrawRectangle(padL, h - 28, 12, 12, hairline, 1f);
        string stats = $"γ {_gamma:0.00}  CON {(int)Math.Round(_contrast * 100)}%  VIB {(int)Math.Round(_vibrance * 100)}%";
        ds.DrawText(stats, new Rect(padL + 18, h - 30, metaW - padL - 26, 16), muted, monoFmt);

        // Right Interactive Spectrum + 16-Step Luminance Ramp + ColorChecker Swatches
        float sx = metaW + 20f;
        float sw = Math.Max(80f, w - sx - 24f);
        float topPad = 14f;
        float botPad = 14f;
        float gap = 7f;
        float availH = Math.Max(48f, h - topPad - botPad - gap * 2f);
        float specH = availH * 0.40f;
        float rampH = availH * 0.28f;
        float chipH = availH * 0.32f;

        // Band 1: Continuous live hue spectrum
        const int specCols = 120;
        float colW = sw / specCols;
        for (int i = 0; i < specCols; i++)
        {
            var (r, g, b) = HslToRgb((i / (double)specCols) * 360.0, 0.84, 0.52);
            ds.FillRectangle(sx + i * colW, topPad, colW + 0.6f, specH, TransformRgb(r, g, b));
        }
        ds.DrawRectangle(sx, topPad, sw, specH, hairline, 1f);

        // Band 2: 16-step grayscale luminance ramp
        float rampY = topPad + specH + gap;
        const int graySteps = 16;
        float stepW = sw / graySteps;
        for (int i = 0; i < graySteps; i++)
        {
            double v = (i / (double)(graySteps - 1)) * 255.0;
            ds.FillRectangle(sx + i * stepW, rampY, stepW + 0.5f, rampH, TransformRgb(v, v, v));
        }
        ds.DrawRectangle(sx, rampY, sw, rampH, hairline, 1f);

        // Band 3: 8 ColorChecker reference swatches
        float chipY = rampY + rampH + gap;
        float chipGap = 5f;
        float chipW = (sw - chipGap * (ReferenceSwatches.Length - 1)) / ReferenceSwatches.Length;
        for (int i = 0; i < ReferenceSwatches.Length; i++)
        {
            var swc = ReferenceSwatches[i];
            float cx = sx + i * (chipW + chipGap);
            ds.FillRectangle(cx, chipY, chipW, chipH, TransformRgb(swc.R, swc.G, swc.B));
            ds.DrawRectangle(cx, chipY, chipW, chipH, hairline, 1f);
        }
    }
}
