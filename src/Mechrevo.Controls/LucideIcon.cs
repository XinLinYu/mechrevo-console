using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Mechrevo.Controls;

public enum LucideGlyph
{
    Logo, Search, Plug, Sun, Moon, Menu, Grid, Sliders, Gauge, Keyboard,
    Battery, Monitor, Cpu, Fan, Wind, ArrowUpRight, ArrowLeft, Lock,
    Touchpad, Usb, Bell, Camera, Wifi, Bluetooth, Activity, Shield,
    Copy, RotateCcw, Power, Sparkles, Laptop, Zap, Check, Close, SlidersHorizontal,
    Minus, Maximize, Restore, Layers, Plus, Trash, FolderOpen, AlertTriangle, AutoTheme,
    ArrowUpCircle, ArrowUp, ArrowDown, Download, RefreshCw, ExternalLink, Loader, Gamepad, Github
}

/// <summary>
/// Pure 24x24 minimalist Lucide vector icon control (stroke-width 1.75, round caps &amp; joins).
/// Fixed physical pixel sizing — never scales up on window maximize.
/// </summary>
public sealed class LucideIcon : UserControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(LucideGlyph), typeof(LucideIcon),
        new PropertyMetadata(LucideGlyph.Grid, OnVisualPropertyChanged));

    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize), typeof(double), typeof(LucideIcon),
        new PropertyMetadata(16.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty StrokeWeightProperty = DependencyProperty.Register(
        nameof(StrokeWeight), typeof(double), typeof(LucideIcon),
        new PropertyMetadata(1.75, OnVisualPropertyChanged));

    private readonly Viewbox _viewbox;
    private readonly Canvas _canvas;

    public LucideGlyph Glyph
    {
        get => (LucideGlyph)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public double StrokeWeight
    {
        get => (double)GetValue(StrokeWeightProperty);
        set => SetValue(StrokeWeightProperty, value);
    }

    public LucideIcon()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        _canvas = new Canvas { Width = 24, Height = 24 };
        _viewbox = new Viewbox
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Child = _canvas
        };
        Content = _viewbox;

        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => ApplyBrush());
        RebuildShapes();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LucideIcon ic) ic.RebuildShapes();
    }

    private void ApplyBrush()
    {
        var fg = Foreground;
        foreach (var child in _canvas.Children)
        {
            if (child is Shape s) s.Stroke = fg;
        }
    }

    private void RebuildShapes()
    {
        _viewbox.Width = IconSize;
        _viewbox.Height = IconSize;
        _canvas.Children.Clear();

        double sw = StrokeWeight;
        var fg = Foreground;

        void AddPath(string data)
        {
            var path = new ShapePath
            {
                Data = (Geometry)XamlReader.Load($"<Geometry xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">{data}</Geometry>"),
                Stroke = fg,
                StrokeThickness = sw,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            _canvas.Children.Add(path);
        }

        void AddLine(double x1, double y1, double x2, double y2)
        {
            _canvas.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = fg,
                StrokeThickness = sw,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }

        void AddCircle(double cx, double cy, double r)
        {
            var el = new Ellipse
            {
                Width = r * 2, Height = r * 2,
                Stroke = fg,
                StrokeThickness = sw
            };
            Canvas.SetLeft(el, cx - r);
            Canvas.SetTop(el, cy - r);
            _canvas.Children.Add(el);
        }

        void AddRect(double x, double y, double w, double h, double rx = 0)
        {
            var rect = new Rectangle
            {
                Width = w, Height = h,
                RadiusX = rx, RadiusY = rx,
                Stroke = fg,
                StrokeThickness = sw,
                StrokeLineJoin = PenLineJoin.Round
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _canvas.Children.Add(rect);
        }

        switch (Glyph)
        {
            case LucideGlyph.Logo:
                AddPath("M12 2.5 L20.5 7.3 L20.5 16.7 L12 21.5 L3.5 16.7 L3.5 7.3 Z");
                AddPath("M7.5 15 L7.5 9 L12 12.8 L16.5 9 L16.5 15");
                break;
            case LucideGlyph.Search:
                AddCircle(11, 11.5, 7.5);
                AddLine(20.5, 21, 16.5, 17);
                break;
            case LucideGlyph.Plug:
                AddLine(12, 22, 12, 17);
                AddLine(9, 8, 9, 2);
                AddLine(15, 8, 15, 2);
                AddPath("M18 8 L18 13 A4 4 0 0 1 14 17 L10 17 A4 4 0 0 1 6 13 L6 8 Z");
                break;
            case LucideGlyph.Sun:
                AddCircle(12, 12, 4);
                AddLine(12, 2, 12, 4);
                AddLine(12, 20, 12, 22);
                AddLine(4.93, 4.93, 6.34, 6.34);
                AddLine(17.66, 17.66, 19.07, 19.07);
                AddLine(2, 12, 4, 12);
                AddLine(20, 12, 22, 12);
                AddLine(6.34, 17.66, 4.93, 19.07);
                AddLine(19.07, 4.93, 17.66, 6.34);
                break;
            case LucideGlyph.Moon:
                AddPath("M12 3 A6 6 0 0 0 21 12 A9 9 0 1 1 12 3 Z");
                break;
            case LucideGlyph.Menu:
                AddLine(4, 6, 20, 6);
                AddLine(4, 12, 20, 12);
                AddLine(4, 18, 20, 18);
                break;
            case LucideGlyph.Grid:
                AddRect(3, 3, 7, 7, 1.2);
                AddRect(14, 3, 7, 7, 1.2);
                AddRect(14, 14, 7, 7, 1.2);
                AddRect(3, 14, 7, 7, 1.2);
                break;
            case LucideGlyph.Sliders:
            case LucideGlyph.SlidersHorizontal:
                AddLine(21, 5, 14, 5); AddLine(10, 5, 3, 5); AddLine(14, 3, 14, 7);
                AddLine(21, 12, 12, 12); AddLine(8, 12, 3, 12); AddLine(8, 10, 8, 14);
                AddLine(21, 19, 16, 19); AddLine(12, 19, 3, 19); AddLine(16, 17, 16, 21);
                break;
            case LucideGlyph.Gauge:
                AddLine(12, 15.25, 16, 11.25);
                AddPath("M3.34 20.25 A10 10 0 1 1 20.66 20.25");
                break;
            case LucideGlyph.Keyboard:
                AddRect(2, 4, 20, 16, 2);
                AddLine(6, 8, 6.2, 8); AddLine(10, 8, 10.2, 8); AddLine(14, 8, 14.2, 8); AddLine(18, 8, 18.2, 8);
                AddLine(8, 12, 8.2, 12); AddLine(12, 12, 12.2, 12); AddLine(16, 12, 16.2, 12);
                AddLine(7, 16, 17, 16);
                break;
            case LucideGlyph.Battery:
                AddRect(2, 7, 16, 10, 2);
                AddLine(22, 11, 22, 13);
                AddLine(6, 10.5, 6, 13.5);
                AddLine(10, 10.5, 10, 13.5);
                AddLine(14, 10.5, 14, 13.5);
                break;
            case LucideGlyph.Monitor:
                AddRect(2, 3.5, 20, 14, 2);
                AddLine(8, 21.5, 16, 21.5);
                AddLine(12, 17.5, 12, 21.5);
                break;
            case LucideGlyph.Cpu:
                AddRect(4, 4, 16, 16, 2);
                AddRect(9, 9, 6, 6, 1);
                AddLine(15, 2, 15, 4); AddLine(15, 20, 15, 22);
                AddLine(9, 2, 9, 4); AddLine(9, 20, 9, 22);
                AddLine(2, 9, 4, 9); AddLine(20, 9, 22, 9);
                AddLine(2, 15, 4, 15); AddLine(20, 15, 22, 15);
                break;
            case LucideGlyph.Fan:
                AddPath("M10.83 16.38 A6.08 6.08 0 0 1 2.21 9.38 L7.62 10.83 A6.08 6.08 0 0 1 14.62 2.21 L13.17 7.62 A6.08 6.08 0 0 1 21.79 14.62 L16.38 13.17 A6.08 6.08 0 0 1 9.38 21.79 L10.83 16.38 Z");
                AddCircle(12, 12, 1);
                break;
            case LucideGlyph.Wind:
                AddPath("M17.7 7.7 A2.5 2.5 0 1 1 19.5 12 L2 12");
                AddPath("M9.6 4.6 A2 2 0 1 1 11 8 L2 8");
                AddPath("M12.6 19.4 A2 2 0 1 0 14 16 L2 16");
                break;
            case LucideGlyph.ArrowUpRight:
                AddPath("M6 6 L18 6 L18 18");
                AddLine(6, 18, 18, 6);
                break;
            case LucideGlyph.ArrowLeft:
                AddPath("M12 19 L5 12 L12 5");
                AddLine(19, 12, 5, 12);
                break;
            case LucideGlyph.Lock:
                AddRect(3, 11, 18, 11, 2);
                AddPath("M7 11 L7 7 A5 5 0 0 1 17 7 L17 11");
                break;
            case LucideGlyph.Touchpad:
                AddRect(2, 4, 20, 16, 2);
                AddLine(2, 14, 22, 14);
                AddLine(12, 14, 12, 20);
                break;
            case LucideGlyph.Usb:
                AddCircle(10, 7, 1);
                AddCircle(4, 20, 1);
                AddLine(4.7, 19.3, 19, 5);
                AddPath("M21 3 L18 4 L20 6 Z");
                AddPath("M9.26 7.68 L5 12 L7 17");
                AddPath("M10 14 L15 16 L18.5 12.5");
                break;
            case LucideGlyph.Bell:
                AddPath("M6 8.25 A6 6 0 0 1 18 8.25 C18 15.25 21 17.25 21 17.25 L3 17.25 C3 17.25 6 15.25 6 8.25");
                AddPath("M10.3 21.25 A1.94 1.94 0 0 0 13.7 21.25");
                break;
            case LucideGlyph.Camera:
                AddPath("M14.5 4 L9.5 4 L7 7 L4 7 A2 2 0 0 0 2 9 L2 18 A2 2 0 0 0 4 20 L20 20 A2 2 0 0 0 22 18 L22 9 A2 2 0 0 0 20 7 L17 7 Z");
                AddCircle(12, 13, 3);
                break;
            case LucideGlyph.Wifi:
                AddLine(12, 19.5, 12.2, 19.5);
                AddPath("M2 8.32 A15 15 0 0 1 22 8.32");
                AddPath("M5 12.36 A10 10 0 0 1 19 12.36");
                AddPath("M8.5 15.93 A5 5 0 0 1 15.5 15.93");
                break;
            case LucideGlyph.Bluetooth:
                AddPath("M7 7 L17 17 L12 22 L12 2 L17 7 L7 17");
                break;
            case LucideGlyph.Activity:
                AddPath("M22 12 L18 12 L15 20 L9 4 L6 12 L2 12");
                break;
            case LucideGlyph.Shield:
                AddPath("M12 22 C12 22 20 18 20 12 L20 5 L12 2 L4 5 L4 12 C4 18 12 22 12 22 Z");
                AddPath("M9 12 L11 14 L15 10");
                break;
            case LucideGlyph.Copy:
                AddRect(8, 8.5, 13, 13, 2);
                AddPath("M4 16.5 C2.9 16.5 2 15.6 2 14.5 L2 4.5 C2 3.4 2.9 2.5 4 2.5 L14 2.5 C15.1 2.5 16 3.4 16 4.5");
                break;
            case LucideGlyph.RotateCcw:
                AddPath("M3 12 A9 9 0 1 0 12 3 A9.75 9.75 0 0 0 5.26 5.74 L3 8");
                AddPath("M3 3 L3 8 L8 8");
                break;
            case LucideGlyph.Power:
                AddLine(12, 2, 12, 12);
                AddPath("M18.4 6.6 A9 9 0 1 1 5.63 6.64");
                break;
            case LucideGlyph.Sparkles:
                AddPath("M12 3 L14.1 9.9 L21 12 L14.1 14.1 L12 21 L9.9 14.1 L3 12 L9.9 9.9 Z");
                break;
            case LucideGlyph.Laptop:
                AddPath("M20 15.6 L20 6.6 A2 2 0 0 0 18 4.6 L6 4.6 A2 2 0 0 0 4 6.6 L4 15.6");
                AddPath("M2 15.6 L22 15.6 L20.7 18.8 A1 1 0 0 1 19.8 19.4 L4.2 19.4 A1 1 0 0 1 3.3 18.8 Z");
                break;
            case LucideGlyph.Zap:
                AddPath("M13 2 L4 14 L11 14 L10 22 L20 10 L13 10 Z");
                break;
            case LucideGlyph.Check:
                AddPath("M20 6.5 L9 17.5 L4 12.5");
                break;
            case LucideGlyph.Close:
                AddLine(18, 6, 6, 18);
                AddLine(6, 6, 18, 18);
                break;
            case LucideGlyph.Minus:
                AddLine(5, 12, 19, 12);
                break;
            case LucideGlyph.Maximize:
                AddRect(5, 5, 14, 14, 1.5);
                break;
            case LucideGlyph.Restore:
                AddRect(4, 7.5, 12.5, 12.5, 1.5);
                AddPath("M7.5 7.5 L7.5 5 A1.5 1.5 0 0 1 9 3.5 L18.5 3.5 A1.5 1.5 0 0 1 20 5 L20 14.5 A1.5 1.5 0 0 1 18.5 16 L16.5 16");
                break;
            case LucideGlyph.Layers:
                AddPath("M12 2.5 L21 7.5 L12 12.5 L3 7.5 Z");
                AddPath("M3 12.5 L12 17.5 L21 12.5");
                AddPath("M3 17 L12 21.5 L21 17");
                break;
            case LucideGlyph.Plus:
                AddLine(12, 5, 12, 19);
                AddLine(5, 12, 19, 12);
                break;
            case LucideGlyph.Trash:
                AddLine(3, 6, 21, 6);
                AddPath("M8 6 L8 4 A1 1 0 0 1 9 3 L15 3 A1 1 0 0 1 16 4 L16 6");
                AddPath("M19 6 L18 20 A2 2 0 0 1 16 22 L8 22 A2 2 0 0 1 6 20 L5 6");
                AddLine(10, 11, 10, 17);
                AddLine(14, 11, 14, 17);
                break;
            case LucideGlyph.FolderOpen:
                AddPath("M4 19 L19.2 19 A1.8 1.8 0 0 0 21 17.5 L22 9.5 A1.5 1.5 0 0 0 20.5 8 L11 8 L9 5 L3.5 5 A1.5 1.5 0 0 0 2 6.5 L2 17 A2 2 0 0 0 4 19 Z");
                break;
            case LucideGlyph.AlertTriangle:
                AddPath("M10.3 3.2 L2.2 17.4 A2 2 0 0 0 3.9 20.4 L20.1 20.4 A2 2 0 0 0 21.8 17.4 L13.7 3.2 A2 2 0 0 0 10.3 3.2 Z");
                AddLine(12, 8.9, 12, 12.9);
                AddLine(12, 16.4, 12.05, 16.4);
                break;
            case LucideGlyph.AutoTheme:
                AddCircle(12, 12, 8.5);
                AddPath("M12 3.5 L12 20.5");
                AddPath("M12 7 L16 11");
                AddPath("M12 11.5 L17.5 17");
                AddPath("M12 16 L15 19");
                break;
            case LucideGlyph.ArrowUpCircle:
                AddCircle(12, 12, 9.5);
                AddPath("M16 12 L12 8 L8 12");
                AddLine(12, 16, 12, 8);
                break;
            case LucideGlyph.ArrowUp:
                AddPath("M5 12 L12 5 L19 12");
                AddLine(12, 19, 12, 5);
                break;
            case LucideGlyph.ArrowDown:
                AddLine(12, 5, 12, 19);
                AddPath("M19 12 L12 19 L5 12");
                break;
            case LucideGlyph.Download:
                AddPath("M21 15 L21 19 A2 2 0 0 1 19 21 L5 21 A2 2 0 0 1 3 19 L3 15");
                AddPath("M7 10 L12 15 L17 10");
                AddLine(12, 15, 12, 3);
                break;
            case LucideGlyph.RefreshCw:
                AddPath("M21 12 A9 9 0 0 0 6 5.3 L3 8");
                AddPath("M3 3 L3 8 L8 8");
                AddPath("M3 12 A9 9 0 0 0 18 18.7 L21 16");
                AddPath("M16 16 L21 16 L21 21");
                break;
            case LucideGlyph.ExternalLink:
                AddPath("M15 2.5 L21 2.5 L21 8.5");
                AddLine(10, 13.5, 21, 2.5);
                AddPath("M18 12.5 L18 18.5 A2 2 0 0 1 16 20.5 L5 20.5 A2 2 0 0 1 3 18.5 L3 7.5 A2 2 0 0 1 5 5.5 L11 5.5");
                break;
            case LucideGlyph.Loader:
                AddPath("M21 12 A9 9 0 1 1 12 3");
                break;
            case LucideGlyph.Gamepad:
                AddRect(2, 6, 20, 12, 3);
                AddLine(6, 12, 10, 12);
                AddLine(8, 10, 8, 14);
                AddLine(15, 13, 15.05, 13);
                AddLine(18, 11, 18.05, 11);
                break;
            case LucideGlyph.Github:
                AddPath("M15 22 L15 18 A4.8 4.8 0 0 0 14 14.5 C17 14.5 20 12.5 20 9 C20.08 7.75 19.73 6.52 19 5.5 C19.28 4.35 19.28 3.15 19 2 C19 2 18 2 16 3.5 C13.36 3 10.64 3 8 3.5 C6 2 5 2 5 2 C4.7 3.15 4.7 4.35 5 5.5 A5.403 5.403 0 0 0 4 9 C4 12.5 7 14.5 10 14.5 C9.61 14.99 9.32 15.55 9.15 16.15 C8.98 16.75 8.93 17.38 9 18 L9 22");
                AddPath("M9 18 C4.49 20 4 16 2 16");
                break;
        }
    }
}
