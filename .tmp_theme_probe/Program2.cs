using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

class Program2
{
    [STAThread]
    static void Main()
    {
        AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
            .SetupWithoutStarting();
        var app = Application.Current!;
        app.RequestedThemeVariant = ThemeVariant.Light;
        var c = new UserControl();
        var win = new Window { Content = c }; win.Show(); var ok = c.TryFindResource("TextBrush", ThemeVariant.Light, out var v);
        Console.WriteLine($"overload works: {ok} -> {(v as ISolidColorBrush)?.Color}");
        var ok2 = ((IResourceHost)c).TryGetResource("TextBrush", ThemeVariant.Light, out var v2);
        Console.WriteLine($"IResourceHost works: {ok2} -> {(v2 as ISolidColorBrush)?.Color}");
    }
}

