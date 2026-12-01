using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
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
            UpdateGuiFontResources(Preferences);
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

    internal static FontFamily ResolveGuiFontFamily(AppPreferences preferences)
    {
        var system = Localization.CurrentLanguage == Localization.SimplifiedChinese
            ? "Microsoft YaHei UI, Microsoft YaHei, Segoe UI Variable, Segoe UI"
            : "Segoe UI Variable, Segoe UI, Microsoft YaHei UI";
        return new FontFamily(preferences.GuiFontFamily == "noto-sans-sc" ? "Noto Sans SC, " + system : system);
    }

    internal static void UpdateGuiFontResources(AppPreferences preferences)
    {
        var family = ResolveGuiFontFamily(preferences);
        Current.Resources["GuiFontFamily"] = family;
        Current.Resources["ContentControlThemeFontFamily"] = family;
        Current.Resources["TextControlThemeFontFamily"] = family;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, object> GuiFontHooks = new();

    /// <summary>Apply interface typography to native text and future loaded template content; icon glyphs keep their font.</summary>
    internal static void ApplyGuiFont(DependencyObject root, AppPreferences preferences)
    {
        var family = ResolveGuiFontFamily(preferences);
        var visited = new HashSet<DependencyObject>();
        Visit(root);
        void Visit(DependencyObject element)
        {
            if (!visited.Add(element)) return;
            if (element is IconElement or IconSourceElement or Microsoft.UI.Xaml.Controls.WebView2) return;
            if (element is TextBlock text)
            {
                if (!PreserveSpecialFont(text.FontFamily)) text.FontFamily = family;
            }
            else if (element is RichTextBlock richText)
            {
                if (!PreserveSpecialFont(richText.FontFamily)) richText.FontFamily = family;
            }
            else if (element is Control control)
            {
                if (!PreserveSpecialFont(control.FontFamily)) control.FontFamily = family;
            }
            if (element is FrameworkElement framework && !GuiFontHooks.TryGetValue(framework, out _))
            {
                GuiFontHooks.Add(framework, new());
                framework.Loaded += (_, _) => ApplyGuiFont(framework, Preferences);
            }
            if (element is UIElement)
            {
                var count = VisualTreeHelper.GetChildrenCount(element);
                for (var index = 0; index < count; index++) Visit(VisualTreeHelper.GetChild(element, index));
            }
            if (element is ContentControl { Content: DependencyObject content }) Visit(content);
            if (element is MenuFlyout menu)
                foreach (var item in menu.Items) Visit(item);
            if (element is MenuFlyoutSubItem submenu)
                foreach (var item in submenu.Items) Visit(item);
        }
    }

    private static bool PreserveSpecialFont(FontFamily? family)
    {
        var source = family?.Source ?? "";
        return source.Contains("MDL2", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Fluent Icons", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Segoe UI Symbol", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("Courier New", StringComparison.OrdinalIgnoreCase);
    }

    internal static void LogException(Exception ex)
        => LogDiagnostic(ex.ToString());

    private static readonly object DiagnosticLogGate = new();

    internal static void LogDiagnostic(string message)
    {
        try
        {
            if (Storage is null || !Preferences.EnableDiagnosticLogging) return;
            lock (DiagnosticLogGate)
            {
                Directory.CreateDirectory(Storage.LogsDirectory);
                var file = Path.Combine(Storage.LogsDirectory, "app.log");
                if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024)
                    File.Move(file, Path.Combine(Storage.LogsDirectory, "app.previous.log"), true);
                File.AppendAllText(file, $"{DateTimeOffset.Now:O} {message}\n");
            }
        }
        catch { /* Logging must not hide the original error. */ }
    }
}
