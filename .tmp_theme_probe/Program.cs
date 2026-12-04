using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

class TestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://probe/"))
        {
            Source = new Uri("avares://probe/Dict.axaml")
        });
    }
}

class Program
{
    static string Show(object? v) => v is ISolidColorBrush b ? b.Color.ToString() : v?.ToString() ?? "<null>";

    [STAThread]
    static void MainOld()
    {
        AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
            .SetupWithoutStarting();

        var app = Application.Current!;
        app.RequestedThemeVariant = ThemeVariant.Light;
        Console.WriteLine($"app actual variant: {app.ActualThemeVariant}");

        var detached = new UserControl();
        Console.WriteLine($"detached this.TryFindResource TextBrush: {detached.TryFindResource("TextBrush", out var d1)} -> {Show(d1)}");
        Console.WriteLine($"detached app.TryFindResource TextBrush: {app.TryFindResource("TextBrush", out var d2)} -> {Show(d2)}");

        var win = new Window { Content = detached };
        win.Show();
        Console.WriteLine($"control variant: {detached.ActualThemeVariant}");
        Console.WriteLine($"attached this.TryFindResource TextBrush: {detached.TryFindResource("TextBrush", out var a1)} -> {Show(a1)}");
        Console.WriteLine($"attached this.TryFindResource Text3: {detached.TryFindResource("Text3Brush", out var a2)} -> {Show(a2)}");
        Console.WriteLine($"attached app.TryFindResource TextBrush: {app.TryFindResource("TextBrush", out var a3)} -> {Show(a3)}");
        Console.WriteLine($"explicit light app.TryGetResource TextBrush: {app.TryGetResource("TextBrush", ThemeVariant.Light, out var e1)} -> {Show(e1)}");
        Console.WriteLine($"explicit dark app.TryGetResource TextBrush: {app.TryGetResource("TextBrush", ThemeVariant.Dark, out var e2)} -> {Show(e2)}");
    }
}
