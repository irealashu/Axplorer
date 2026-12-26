using Microsoft.UI.Xaml;

namespace Axplorer.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        try
        {
            var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Axplorer");
            Directory.CreateDirectory(logDir);
            File.WriteAllText(
                Path.Combine(logDir, "crash.log"),
                $"[{DateTime.Now:O}] {e.Message}\n{e.Exception}\n");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cliArgs = Environment.GetCommandLineArgs();
        string? initialPath = cliArgs.Length > 1 && Directory.Exists(cliArgs[1]) ? cliArgs[1] : null;
        _window = new MainWindow(initialPath);
        _window.Activate();
    }
}
