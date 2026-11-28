using Mechrevo.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mechrevo.Console;

/// <summary>
/// Signature Motion Case 1 Helper: drives continuous 2px emerald rail indicators across any
/// equal-column flush segmented strip (Overview/Performance 4-mode, Battery 3/4-mode,
/// Lighting 4-effect, Display 7-preset, Graphics MUX 2-pane, Bottom-Left Day/Dark).
/// </summary>
public static class FlushStripHelper
{
    public static void UpdateSlidingIndicator(Grid containerGrid, FrameworkElement indicatorBar, int activeIndex, int totalColumns, bool animate)
    {
        if (totalColumns <= 0 || activeIndex < 0 || activeIndex >= totalColumns)
        {
            indicatorBar.Opacity = 0;
            return;
        }

        double w = containerGrid.ActualWidth;
        if (w <= 4) return;

        indicatorBar.Opacity = 1;
        double colW = w / totalColumns;
        double targetX = colW * activeIndex;
        BezierMotionSystem.AnimateHorizontalRailIndicator(indicatorBar, targetX, colW, animate);
    }

    public static void StyleFlushSegment(Button button, TextBlock? title, TextBlock? sub, bool active, bool isLight)
    {
        button.Background = active
            ? ThemeBrushHelper.Get("AccentTealWashBrush", isLight)
            : new SolidColorBrush(Colors.Transparent);

        if (title is not null)
        {
            title.Foreground = ThemeBrushHelper.Get(active ? "AccentTealBrush" : "TextSecondaryBrush", isLight);
        }
        if (sub is not null)
        {
            sub.Foreground = ThemeBrushHelper.Get(active ? "AccentTealBrush" : "TextMutedBrush", isLight);
            sub.Opacity = active ? 0.9 : 1.0;
        }
    }
}
