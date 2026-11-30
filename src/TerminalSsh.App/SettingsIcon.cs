using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TerminalSsh.App;

/// <summary>Small native vectors with one consistent 20px grid and 1.5px stroke.</summary>
internal static class SettingsIcon
{
    internal static FrameworkElement Create(string key, double size = 20)
    {
        var data = key switch
        {
            "back" => "M11.5,4.5 L6,10 L11.5,15.5 M6,10 H17",
            "general" => "M3,5 H17 M3,10 H17 M3,15 H17 M7,3 V7 M13,8 V12 M8,13 V17",
            "appearance" => "M10,3 A7,7 0 1 0 17,10 A2,2 0 0 0 15,8 H13 A2,2 0 0 1 11,6 V5 A2,2 0 0 0 10,3 Z M6,6.5 H6.1 M4.8,10 H4.9 M7,13.6 H7.1 M11,14.7 H11.1",
            "terminal" => "M4,3.5 H16 Q17,3.5 17,4.5 V15.5 Q17,16.5 16,16.5 H4 Q3,16.5 3,15.5 V4.5 Q3,3.5 4,3.5 Z M6,7 L9,10 L6,13 M11,13 H14",
            "connections" => "M7.5,6.5 L10,4 A3.5,3.5 0 0 1 15,9 L12.5,11.5 M12.5,13.5 L10,16 A3.5,3.5 0 0 1 5,11 L7.5,8.5 M7,13 L13,7",
            "storage" => "M3,6 V4.5 Q3,3.5 4,3.5 H8 L10,6 H16 Q17,6 17,7 V15 Q17,16 16,16 H4 Q3,16 3,15 Z",
            "about" => "M10,3 A7,7 0 1 1 10,17 A7,7 0 1 1 10,3 Z M10,9 V14 M10,6 H10.1",
            "language" => "M3,5 H12 M7.5,3 V5 M5,5 Q5,10 11,13 M10,5 Q9,11 3,14 M11,17 L14.5,8 L18,17 M12.2,14 H16.8",
            "tray" => "M3,11 V15 Q3,16 4,16 H16 Q17,16 17,15 V11 M3,11 H7 L8.5,13 H11.5 L13,11 H17 M10,3 V9 M7.5,6.5 L10,9 L12.5,6.5",
            "confirm" => "M10,2.8 L16,5.2 V10.2 Q16,14.5 10,17.2 Q4,14.5 4,10.2 V5.2 Z M7,9.7 L9,11.7 L13,7.7",
            "security" => "M6,9 V6.5 A4,4 0 0 1 14,6.5 V9 M4.5,9 H15.5 Q16.5,9 16.5,10 V16 Q16.5,17 15.5,17 H4.5 Q3.5,17 3.5,16 V10 Q3.5,9 4.5,9 Z M10,12.2 V14.2",
            "font" => "M3,15.5 L8,4.5 L13,15.5 M5,11.5 H11 M13,7 H18 M15.5,7 V15.5",
            "cursor" => "M6,3 H14 M10,3 V17 M6,17 H14",
            "copy" => "M7,6 H16 Q17,6 17,7 V16 Q17,17 16,17 H7 Q6,17 6,16 V7 Q6,6 7,6 Z M13,6 V3 H3 V13 H6",
            "history" => "M3.5,8 A6.7,6.7 0 1 1 4.5,14 M3.5,3.8 V8 H7.7 M10,6 V10 L13,12",
            "refresh" => "M16.5,8 A6.7,6.7 0 0 0 4.3,6 M3.5,12 A6.7,6.7 0 0 0 15.7,14 M16.5,3.5 V8 H12 M3.5,16.5 V12 H8",
            "timer" => "M7,2.5 H13 M10,2.5 V5 M10,5 A6,6 0 1 1 10,17 A6,6 0 1 1 10,5 Z M10,8 V11 L12.5,12.5 M15,5.5 L16.5,4",
            "cache" => "M10,3 A7,7 0 1 1 10,17 A7,7 0 1 1 10,3 Z M3,10 H17 M10,3 Q5.5,10 10,17 M10,3 Q14.5,10 10,17",
            "logs" => "M5,3 H12 L16,7 V16 Q16,17 15,17 H5 Q4,17 4,16 V4 Q4,3 5,3 Z M12,3 V7 H16 M7,10 H13 M7,13 H12",
            "reset" => "M4,8 A6.5,6.5 0 1 1 4.5,14 M4,3.5 V8 H8.5 M9,10 H13",
            "runtime" => "M6,6 H14 V14 H6 Z M8,3 V6 M12,3 V6 M8,14 V17 M12,14 V17 M3,8 H6 M3,12 H6 M14,8 H17 M14,12 H17",
            "components" => "M3.5,3.5 H8.5 V8.5 H3.5 Z M11.5,3.5 H16.5 V8.5 H11.5 Z M3.5,11.5 H8.5 V16.5 H3.5 Z M11.5,11.5 H16.5 V16.5 H11.5 Z",
            _ => "M4,4 H16 V16 H4 Z M7,7 H13 M7,10 H13 M7,13 H11"
        };
        var vector = (Viewbox)Microsoft.UI.Xaml.Markup.XamlReader.Load($$"""
            <Viewbox xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Stretch="Uniform">
              <Canvas Width="20" Height="20">
                <Path Data="{{data}}" Stroke="{ThemeResource TextFillColorPrimaryBrush}" StrokeThickness="1.5"
                      StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"/>
              </Canvas>
            </Viewbox>
            """);
        vector.Width = vector.Height = size;
        vector.IsHitTestVisible = false;
        return vector;
    }
}
