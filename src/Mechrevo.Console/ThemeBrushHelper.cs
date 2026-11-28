using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mechrevo.Console;

/// <summary>
/// Resolves theme-aware brushes cleanly from Application merged ThemeDictionaries
/// so runtime Dark &lt;-&gt; Daytime switching updates every code-behind styled surface instantaneously.
/// </summary>
public static class ThemeBrushHelper
{
    public static Brush Get(string key, bool isLight)
    {
        string dictKey = isLight ? "Light" : "Dark";
        foreach (var md in Application.Current.Resources.MergedDictionaries)
        {
            if (md.ThemeDictionaries.TryGetValue(dictKey, out var themeObj) &&
                themeObj is ResourceDictionary td &&
                td.TryGetValue(key, out var val) &&
                val is Brush b)
            {
                return b;
            }
        }
        return (Brush)Application.Current.Resources[key];
    }

    public static Color GetColor(string key, bool isLight)
        => Get(key, isLight) is SolidColorBrush sb ? sb.Color : Color.FromArgb(255, 20, 184, 166);
}
