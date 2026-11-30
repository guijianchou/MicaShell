using Microsoft.UI.Xaml;
using TerminalSsh.Core;

namespace TerminalSsh.App;

public partial class App : Application
{
    private MainWindow? _window;
    private SingleInstanceService? _instance;
    private bool _activationPending;
    internal static AppStorage Storage { get; private set; } = null!;
    internal static AppPreferences Preferences { get; private set; } = new();
    internal static PreferencesStore PreferenceStore { get; private set; } = null!;
    internal static string? StartupWarning { get; private set; }
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => LogException(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var commandLine = Environment.GetCommandLineArgs().Skip(1).ToArray();
#if DEBUG
            const bool development = true;
            Storage = commandLine.Contains("--ui-smoke")
                ? AppStorage.ForTest(Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_DIR") ?? throw new InvalidOperationException("Missing smoke directory"))
                : AppStorage.Resolve(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), commandLine, development);
#else
            const bool development = false;
            Storage = AppStorage.Resolve(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), commandLine, development);
#endif
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _instance = await SingleInstanceService.AcquireOrActivateAsync(Storage.RootDirectory, () =>
            {
                if (!dispatcher.TryEnqueue(() =>
                {
                    if (_window is null) _activationPending = true;
                    else _window.RestoreFromExternalActivation();
                })) throw new InvalidOperationException("The running window is closing. Try again after it exits.");
            });
            if (_instance is null) { Exit(); return; }
            try
            {
                await Storage.MigrateLegacyAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerminalSsh"));
            }
            catch (Exception ex) { StartupWarning = ex.Message; }
            PreferenceStore = new(Storage.ConfigDirectory);
            try { Preferences = await PreferenceStore.LoadAsync(); }
            catch (Exception ex) { StartupWarning = ex.Message; }
            Localization.Initialize(Preferences.Language);
            Resources["ContentControlThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily(
                Localization.CurrentLanguage == Localization.SimplifiedChinese ? "Microsoft YaHei UI" : "Segoe UI Variable");
            _window = new MainWindow();
            _window.Closed += (_, _) => { _instance?.Dispose(); _instance = null; };
            _window.Activate();
            if (_activationPending) _window.RestoreFromExternalActivation();
        }
        catch (Exception ex)
        {
            LogException(ex);
            _instance?.Dispose();
            _instance = null;
            // Invalid storage arguments/permissions must not open a second writable profile.
            var error = new Window { Title = "MicaShell — Startup error" };
            error.Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24), IsTextSelectionEnabled = true };
            error.AppWindow.Resize(new Windows.Graphics.SizeInt32(650, 250));
            error.Activate();
        }
    }

    internal static string DataDirectory => Storage.RootDirectory;
    internal static void AcceptPreferences(AppPreferences preferences) => Preferences = preferences;

    internal static void LogException(Exception ex)
    {
        try
        {
            if (Storage is null || !Preferences.EnableDiagnosticLogging) return;
            Directory.CreateDirectory(Storage.LogsDirectory);
            var file = Path.Combine(Storage.LogsDirectory, "app.log");
            if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024)
                File.Move(file, Path.Combine(Storage.LogsDirectory, "app.previous.log"), true);
            File.AppendAllText(file, $"{DateTimeOffset.Now:O} {ex}\n");
        }
        catch { /* Logging must not hide the original error. */ }
    }
}
