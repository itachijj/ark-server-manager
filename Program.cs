using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace ArkManager;

static class Program
{
    public static string[] Arguments = [];
    [STAThread]
    public static int Main(string[] args)
    {
        Arguments = args;
        if (args.Contains("--self-test")) return StateTests.Run();
        if (args.Contains("--rcon-test")) return RconTests.Run().GetAwaiter().GetResult();
        if (args.Contains("--ui-rcon-test"))
            Arguments = ["--ui-rcon-test", "--data-dir=" + Path.Combine(Path.GetTempPath(), "ArkManagerUiTest-" + Guid.NewGuid())];
        return AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
