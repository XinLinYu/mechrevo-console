using Mechrevo.Contracts;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Mechrevo.Controls;

/// <summary>
/// Minimalist Industrial Line-Art Vector Illustration for all 10 Bluetooth peripheral categories.
/// Built on a crisp 120x120 vector coordinate system matching Mechrevo Console's Lucide + Architectural Flat aesthetic,
/// adapting automatically to Dark / Light themes and Connected / Charging / Low-Battery / Offline semantic states.
/// </summary>
public sealed class BluetoothDeviceIllustration : UserControl
{
    public static readonly DependencyProperty CategoryProperty = DependencyProperty.Register(
        nameof(Category), typeof(BluetoothDeviceCategory), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(BluetoothDeviceCategory.Generic, OnVisualChanged));

    public static readonly DependencyProperty GraphicSizeProperty = DependencyProperty.Register(
        nameof(GraphicSize), typeof(double), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(96.0, OnVisualChanged));

    public static readonly DependencyProperty IsConnectedProperty = DependencyProperty.Register(
        nameof(IsConnected), typeof(bool), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(true, OnVisualChanged));

    public static readonly DependencyProperty IsChargingProperty = DependencyProperty.Register(
        nameof(IsCharging), typeof(bool), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(false, OnVisualChanged));

    public static readonly DependencyProperty IsLowBatteryProperty = DependencyProperty.Register(
        nameof(IsLowBattery), typeof(bool), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(false, OnVisualChanged));

    public static readonly DependencyProperty IsLightThemeProperty = DependencyProperty.Register(
        nameof(IsLightTheme), typeof(bool), typeof(BluetoothDeviceIllustration),
        new PropertyMetadata(false, OnVisualChanged));

    private readonly Viewbox _viewbox;
    private readonly Canvas _canvas;

    public BluetoothDeviceCategory Category
    {
        get => (BluetoothDeviceCategory)GetValue(CategoryProperty);
        set => SetValue(CategoryProperty, value);
    }

    public double GraphicSize
    {
        get => (double)GetValue(GraphicSizeProperty);
        set => SetValue(GraphicSizeProperty, value);
    }

    public bool IsConnected
    {
        get => (bool)GetValue(IsConnectedProperty);
        set => SetValue(IsConnectedProperty, value);
    }

    public bool IsCharging
    {
        get => (bool)GetValue(IsChargingProperty);
        set => SetValue(IsChargingProperty, value);
    }

    public bool IsLowBattery
    {
        get => (bool)GetValue(IsLowBatteryProperty);
        set => SetValue(IsLowBatteryProperty, value);
    }

    public bool IsLightTheme
    {
        get => (bool)GetValue(IsLightThemeProperty);
        set => SetValue(IsLightThemeProperty, value);
    }

    public BluetoothDeviceIllustration()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        _canvas = new Canvas { Width = 120, Height = 120 };
        _viewbox = new Viewbox
        {
            Width = 96,
            Height = 96,
            Stretch = Stretch.Uniform,
            Child = _canvas
        };
        Content = _viewbox;
        RebuildShapes();
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BluetoothDeviceIllustration illus)
            illus.RebuildShapes();
    }

    private void RebuildShapes()
    {
        _viewbox.Width = GraphicSize;
        _viewbox.Height = GraphicSize;
        _canvas.Children.Clear();

        bool light = IsLightTheme;
        bool connected = IsConnected;

        Color accentColor = !connected
            ? Color.FromArgb(255, 107, 114, 128)
            : IsCharging
                ? (light ? Color.FromArgb(255, 22, 163, 74) : Color.FromArgb(255, 34, 197, 94))
                : IsLowBattery
                    ? (light ? Color.FromArgb(255, 225, 29, 72) : Color.FromArgb(255, 244, 63, 94))
                    : (light ? Color.FromArgb(255, 13, 148, 136) : Color.FromArgb(255, 20, 184, 166));

        Color mainColor = !connected
            ? Color.FromArgb(255, 107, 114, 128)
            : (light ? Color.FromArgb(255, 31, 41, 55) : Color.FromArgb(255, 229, 231, 235));

        Color detailColor = !connected
            ? (light ? Color.FromArgb(255, 209, 213, 219) : Color.FromArgb(255, 50, 57, 71))
            : (light ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 75, 85, 99));

        Color washColor = !connected
            ? Colors.Transparent
            : Color.FromArgb(light ? (byte)22 : (byte)28, accentColor.R, accentColor.G, accentColor.B);

        var mainBrush = new SolidColorBrush(mainColor);
        var detailBrush = new SolidColorBrush(detailColor);
        var accentBrush = new SolidColorBrush(accentColor);
        var washBrush = new SolidColorBrush(washColor);
        var noneBrush = new SolidColorBrush(Colors.Transparent);

        // Heavier strokes when rendered at small taskbar/list-thumbnail sizes so vector lines stay ultra crisp
        double scaleBoost = GraphicSize <= 20 ? 2.25 : (GraphicSize <= 36 ? 1.35 : 1.0);

        void AddPath(string data, Brush stroke, double sw, Brush? fill = null, double[]? dash = null)
        {
            var p = new ShapePath
            {
                Data = (Geometry)XamlReader.Load($"<Geometry xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">{data}</Geometry>"),
                Stroke = stroke,
                StrokeThickness = sw * scaleBoost,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = fill ?? noneBrush
            };
            if (dash is not null)
            {
                var col = new DoubleCollection();
                foreach (var d in dash) col.Add(d);
                p.StrokeDashArray = col;
            }
            _canvas.Children.Add(p);
        }

        void AddRect(double x, double y, double w, double h, double rx, Brush stroke, double sw, Brush? fill = null)
        {
            var r = new Rectangle
            {
                Width = w,
                Height = h,
                RadiusX = rx,
                RadiusY = rx,
                Stroke = stroke,
                StrokeThickness = sw * scaleBoost,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = fill ?? noneBrush
            };
            Canvas.SetLeft(r, x);
            Canvas.SetTop(r, y);
            _canvas.Children.Add(r);
        }

        void AddCircle(double cx, double cy, double rad, Brush? stroke, double sw, Brush? fill = null)
        {
            var e = new Ellipse
            {
                Width = rad * 2,
                Height = rad * 2,
                Stroke = stroke ?? noneBrush,
                StrokeThickness = stroke is null ? 0 : sw * scaleBoost,
                Fill = fill ?? noneBrush
            };
            Canvas.SetLeft(e, cx - rad);
            Canvas.SetTop(e, cy - rad);
            _canvas.Children.Add(e);
        }

        void AddLine(double x1, double y1, double x2, double y2, Brush stroke, double sw, double[]? dash = null)
        {
            var l = new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = stroke,
                StrokeThickness = sw * scaleBoost,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            if (dash is not null)
            {
                var col = new DoubleCollection();
                foreach (var d in dash) col.Add(d);
                l.StrokeDashArray = col;
            }
            _canvas.Children.Add(l);
        }

        switch (Category)
        {
            case BluetoothDeviceCategory.Headphones:
                AddPath("M24 64 L24 54 A36 36 0 0 1 96 54 L96 64", mainBrush, 2.2);
                AddPath("M30 56 A30 30 0 0 1 90 56", detailBrush, 1.25, dash: new[] { 2.5, 2.5 });
                AddRect(18, 60, 17, 34, 7.5, mainBrush, 2.0, washBrush);
                AddRect(85, 60, 17, 34, 7.5, mainBrush, 2.0, washBrush);
                AddLine(26.5, 68, 26.5, 86, accentBrush, 2.1);
                AddLine(93.5, 68, 93.5, 86, accentBrush, 2.1);
                AddPath("M35 66 L39 66 L39 88 L35 88", detailBrush, 1.4);
                AddPath("M85 66 L81 66 L81 88 L85 88", detailBrush, 1.4);
                break;

            case BluetoothDeviceCategory.Earbuds:
                AddRect(28, 66, 64, 34, 11, mainBrush, 1.95, washBrush);
                AddLine(28, 78, 92, 78, detailBrush, 1.3);
                AddLine(53, 78, 67, 78, mainBrush, 2.0);
                AddCircle(60, 88, 2.5, null, 0, accentBrush);
                AddPath("M34 38 A10 10 0 1 1 48 47 L48 59 A3.5 3.5 0 0 1 41 59 L41 47 A10 10 0 0 1 34 38 Z", mainBrush, 1.9);
                AddCircle(42, 37, 3.0, accentBrush, 1.6);
                AddPath("M86 38 A10 10 0 1 0 72 47 L72 59 A3.5 3.5 0 0 0 79 59 L79 47 A10 10 0 0 0 86 38 Z", mainBrush, 1.9);
                AddCircle(78, 37, 3.0, accentBrush, 1.6);
                break;

            case BluetoothDeviceCategory.Speaker:
                AddRect(22, 34, 76, 52, 10, mainBrush, 2.0, washBrush);
                AddCircle(44, 60, 14, mainBrush, 1.8);
                AddCircle(44, 60, 5, accentBrush, 1.85);
                AddCircle(76, 60, 14, mainBrush, 1.8);
                AddCircle(76, 60, 5, accentBrush, 1.85);
                AddLine(48, 34, 72, 34, accentBrush, 2.6);
                AddLine(34, 90, 46, 90, detailBrush, 2.0);
                AddLine(74, 90, 86, 90, detailBrush, 2.0);
                break;

            case BluetoothDeviceCategory.Mouse:
                AddRect(36, 20, 48, 80, 24, mainBrush, 2.0, washBrush);
                AddLine(60, 20, 60, 52, detailBrush, 1.4);
                AddLine(36, 52, 84, 52, detailBrush, 1.3);
                AddRect(56.5, 30, 7, 15, 3.5, accentBrush, 1.95);
                AddLine(60, 62, 60, 75, accentBrush, 1.8, dash: new[] { 2.0, 2.5 });
                break;

            case BluetoothDeviceCategory.Keyboard:
                AddRect(14, 34, 92, 52, 6, mainBrush, 2.0, washBrush);
                for (int i = 0; i < 5; i++)
                    AddRect(22 + i * 13, 42, 10, 8, 1.5, detailBrush, 1.3);
                AddRect(87, 42, 11, 8, 1.5, accentBrush, 1.55);
                AddRect(22, 54, 13, 8, 1.5, detailBrush, 1.3);
                for (int i = 0; i < 3; i++)
                    AddRect(38 + i * 13, 54, 10, 8, 1.5, detailBrush, 1.3);
                AddRect(77, 54, 21, 8, 1.5, detailBrush, 1.3);
                AddRect(22, 66, 14, 8, 1.5, detailBrush, 1.3);
                AddRect(39, 66, 42, 8, 1.5, accentBrush, 1.7);
                AddRect(84, 66, 14, 8, 1.5, detailBrush, 1.3);
                break;

            case BluetoothDeviceCategory.Gamepad:
                AddPath("M35 38 L85 38 C95 38 102 45 104 56 L107 76 C108.5 85 101 92 93 90 C87 88.5 83 83 79 77 L41 77 C37 83 33 88.5 27 90 C19 92 11.5 85 13 76 L16 56 C18 45 25 38 35 38 Z", mainBrush, 2.0, washBrush);
                AddLine(35, 52, 35, 66, accentBrush, 2.2);
                AddLine(28, 59, 42, 59, accentBrush, 2.2);
                AddCircle(84, 53, 2.3, accentBrush, 1.6);
                AddCircle(91, 59, 2.3, mainBrush, 1.6);
                AddCircle(84, 65, 2.3, mainBrush, 1.6);
                AddCircle(77, 59, 2.3, mainBrush, 1.6);
                AddCircle(48, 69, 5.0, detailBrush, 1.5);
                AddCircle(72, 69, 5.0, detailBrush, 1.5);
                AddCircle(60, 49, 3.0, accentBrush, 1.6);
                break;

            case BluetoothDeviceCategory.Phone:
                AddRect(36, 18, 48, 84, 8, mainBrush, 2.0, washBrush);
                AddLine(52, 26, 68, 26, detailBrush, 1.8);
                AddRect(42, 33, 36, 54, 2, detailBrush, 1.25);
                AddLine(52, 94, 68, 94, accentBrush, 2.1);
                break;

            case BluetoothDeviceCategory.TabletLaptop:
                AddRect(20, 26, 80, 58, 5, mainBrush, 2.0, washBrush);
                AddRect(26, 32, 68, 44, 1.5, detailBrush, 1.25);
                AddPath("M12 88 L108 88 L103 95 L17 95 Z", mainBrush, 1.85);
                AddLine(52, 88, 68, 88, accentBrush, 2.3);
                break;

            case BluetoothDeviceCategory.Wearable:
                AddPath("M46 18 L74 18 L71 34 L49 34 Z", detailBrush, 1.7);
                AddPath("M49 86 L71 86 L74 102 L46 102 Z", detailBrush, 1.7);
                AddRect(37, 34, 46, 52, 12, mainBrush, 2.0, washBrush);
                AddRect(83, 48, 4, 12, 1.5, mainBrush, 1.5);
                AddCircle(60, 60, 13, detailBrush, 1.35);
                AddPath("M60 51 L60 60 L66 64", accentBrush, 2.0);
                break;

            default:
                AddPath("M60 18 L96 39 L96 81 L60 102 L24 81 L24 39 Z", mainBrush, 1.95, washBrush);
                AddPath("M49 48 L71 70 L60 81 L60 39 L71 50 L49 72", accentBrush, 2.2);
                break;
        }
    }
}
