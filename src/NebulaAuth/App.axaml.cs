using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using NebulaAuth.Converters.Background;
using NebulaAuth.Core;
using NebulaAuth.Core.Browser;
using NebulaAuth.Model;
using NebulaAuth.Model.Exceptions;
using NebulaAuth.Model.LinkHost;
using NebulaAuth.Model.Mafiles.Protection;
using NebulaAuth.Utility;
using NebulaAuth.View;
using NebulaAuth.ViewModel;
using NLog;

namespace NebulaAuth;

public partial class App : Application
{
    static partial void DebugOnStarted();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        global::NebulaAuth.Theme.Motion.Install();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Support full application exit via Ctrl+Q (Cmd+Q on macOS) from any interactive window
            InputElement.KeyDownEvent.AddClassHandler<Window>(OnWindowQuitShortcut, RoutingStrategies.Tunnel);
            // Nothing may close the app while only the splash (or no window) is shown
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = StartupAsync(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void OnWindowQuitShortcut(Window window, KeyEventArgs e)
    {
        if (e.Handled) return;
        var commandModifiers = (window.GetPlatformSettings() ?? Current?.PlatformSettings)
            ?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers != commandModifiers) return;
        // Match logical Q (respects QWERTY/AZERTY/Dvorak) and physical Q when a non-Latin layout (e.g. Cyrillic)
        // maps the key to Key.None on X11.
        if (e.Key != Key.Q && !(e.Key == Key.None && e.PhysicalKey == PhysicalKey.Q)) return;

        if (AppHost.MainWindow != null)
        {
            e.Handled = true;
            TrayManager.ExitApplication();
        }
        else if (window.ShowActivated)
        {
            e.Handled = true;
            window.Close();
        }
    }

    private void AboutMenu_Click(object? sender, EventArgs e)
    {
        if (AppHost.MainWindow is not {IsVisible: true, DataContext: MainVM vm} || DialogService.IsDialogOpen) return;
        vm.OpenLinksViewCommand.Execute(null);
    }

    private static async Task StartupAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var splash = new StartupSplash();
        try
        {
            if (DataRoot.TranslocatedApp is { } translocatedApp)
            {
                await ShowTranslocationAsync(splash, translocatedApp);
                splash.Close();
                desktop.Shutdown();
                return;
            }

            if (!DataRoot.IsWritable(DataRoot.Path, out var error))
            {
                throw new DataFolderNotWritableException(DataRoot.Path, error);
            }

            // One process per data folder: a second one must not touch the storage (nor the settings / logs)
            if (!DataRootLock.AcquireForProcess(DataRoot.Path))
            {
                await ShowAlreadyRunningAsync(splash);
                splash.Close();
                desktop.Shutdown(ALREADY_RUNNING_EXIT_CODE);
                return;
            }

            splash.Schedule();
            Shell.InitializeBase();
            // Decode the configured background image off the UI thread while storage and accounts initialize
            BackgroundSourceConverter.Preload(Settings.Instance.BackgroundMode);
            // Readable "Copy mafile" copies of an encrypted storage left by the previous run
            DecryptedMafileClipboard.SweepLeftovers();
            // Embedded browser profile folders left by a crash are removed before any browser can be opened
            SteamBrowser.Initialize();
            // The storage is unlocked and reconciled before any mafile is read (accounts, MAAC, proxies)
            switch (await StartupStorage.OpenAsync(splash))
            {
                case StorageOpenResult.Cancelled:
                    Shell.Logger.Info("Master password prompt cancelled: exit");
                    splash.Close();
                    desktop.Shutdown();
                    return;
                case StorageOpenResult.Failed:
                    splash.Close();
                    desktop.Shutdown(1);
                    return;
            }

            await Shell.InitializeAccounts();
            // The readable "Copy mafile" copy must not outlive the app
            desktop.Exit += (_, _) => DecryptedMafileClipboard.OnAppExit();
            // The embedded browser must not outlive the app (its engine processes and temporary profile)
            desktop.Exit += (_, _) => SteamBrowser.OnAppExit();
            desktop.Exit += (_, _) => NebulaLinkHost.Shutdown();
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;
            // Close any splash before mapping MainWindow and forward the FreeDesktop launch token so compositors
            // with focus-stealing prevention (GNOME Wayland / XWayland) raise and focus MainWindow cleanly.
            splash.Close();
            LinuxStartupNotification.ApplyBeforeShow(mainWindow);
            mainWindow.Show();
            mainWindow.Activate();
            // Hidden-to-tray main window is not closed, so the app keeps running until MainWindow closes or Exit
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            // Files of the storage folders that were not loaded or not converted to the current mode (snackbar + badge)
            StartupStorage.NotifySkippedFilesIfAny();
            DebugOnStarted();
        }
        catch (Exception ex)
        {
            await FailStartupAsync(desktop, splash, ex);
        }
    }

    private const int ALREADY_RUNNING_EXIT_CODE = 3;

    /// <summary>
    ///     Another NebulaAuth process uses this data folder: explains it; the app exits when the window closes. The
    ///     running instance owns the data folder: its settings.json is only read (language, theme), never written; without
    ///     it the system language is used.
    /// </summary>
    private static async Task ShowAlreadyRunningAsync(StartupSplash splash)
    {
        InitUiWithoutSettings();
        // Loading existing settings only reads the file (a missing file would be created: not touched then)
        BestEffort(() =>
        {
            if (!File.Exists(DataRoot.Combine("settings.json"))) return;
            LocManager.SetApplicationLocalization(Settings.Instance.Language);
            ThemeManager.ApplyTheme(Settings.Instance.GetTheme());
        });
        BestEffort(() => LogManager.GetLogger("Logger")
            .Warn("Not started: another NebulaAuth process uses the data folder {dataRoot}", DataRoot.Path));
        splash.Pause();
        var message = LocManager.GetOrDefault(
                          "NebulaAuth is already running with this data folder. Switch to the open NebulaAuth window (it may be minimized to the tray). Two copies of the program can't use the same accounts at the same time.",
                          "DataFolderDialog", "AlreadyRunning") + Environment.NewLine + Environment.NewLine +
                      DataRoot.Path;
        BestEffort(() => Console.Error.WriteLine(message));
        await ShowStartupError(message, "NebulaAuth");
    }

    // Settings (language, theme) live in the data folder, which is not resolved in this state
    private static void InitUiWithoutSettings()
    {
        LocManager.Init();
        LocManager.SetApplicationLocalization(LanguageUtility.DetectPreferredLanguage());
        ThemeManager.ApplyTheme("DefaultTheme");
    }

    /// <summary>
    ///     macOS runs a translocated copy of the app: no data folder is used (anything next to the temporary copy is not
    ///     the user's folder). Explains how to move the app; the app exits when the window closes.
    /// </summary>
    private static async Task ShowTranslocationAsync(StartupSplash splash, string appPath)
    {
        InitUiWithoutSettings();
        Shell.Logger.Warn("Not started: {rule}", DataRoot.Rule);
        splash.Pause();
        var window = new TranslocationWindow(appPath);
        LinuxStartupNotification.ApplyBeforeShow(window);
        window.Show();
        window.Activate();
        await window.Completion;
    }

    // Must never throw: the startup task is not observed, so an exception escaping from here would leave the process
    // running without any window (ShutdownMode is still OnExplicitShutdown)
    private static async Task FailStartupAsync(IClassicDesktopStyleApplicationLifetime desktop, StartupSplash splash,
        Exception ex)
    {
        try
        {
            // Shell.Logger may not exist yet if initialization failed early.
            // Logging can fail too (read-only log directory, broken config): it must not prevent the error message
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            BestEffort(() => (Shell.Logger ?? LogManager.GetLogger("Logger")).Fatal(ex, "Application startup failed"));
            BestEffort(splash.Close);

            var msg = ex.ToString();
            if (ex is CantAlignTimeException)
            {
                BestEffort(() => msg = LocManager.Get("CantAlignTimeError") ?? msg);
            }
            else if (ex is StorageAccessException storageError)
            {
                BestEffort(() => msg = StartupStorage.DescribeError(storageError));
            }
            else if (ex is DataFolderNotWritableException notWritable)
            {
                BestEffort(() =>
                {
                    // Thrown before Shell.Initialize: the settings (language) are not loaded yet
                    LocManager.Init();
                    LocManager.SetApplicationLocalization(LanguageUtility.DetectPreferredLanguage());
                });
                msg = LocManager.GetOrDefault(
                          "NebulaAuth can't write to its data folder. Move the program to a folder your user account can write to (for example, inside your user folder), or allow writing to this folder:",
                          "DataFolderDialog", "NotWritable") + Environment.NewLine + Environment.NewLine +
                      notWritable.Folder + Environment.NewLine + Environment.NewLine + notWritable.InnerException?.Message;
            }

            // Visible when started from a terminal (Linux / macOS), also if the error window below cannot be shown
            BestEffort(() => Console.Error.WriteLine(msg));
            await ShowStartupError(msg);
        }
        catch
        {
            // The error window itself failed: nothing more can be shown
        }
        finally
        {
            try
            {
                desktop.Shutdown(1);
            }
            catch
            {
                Environment.Exit(1);
            }
        }
    }

    private static void BestEffort(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // ignored: used only on the startup failure path
        }
    }

    // Plain error window: the main window and its dialog host do not exist yet
    private static Task ShowStartupError(string message, string title = "Error")
    {
        var tcs = new TaskCompletionSource();
        var okButton = new Button
        {
            Content = "OK",
            MinWidth = 80,
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsDefault = true,
            IsCancel = true
        };
        var panel = new DockPanel {Margin = new Thickness(16)};
        DockPanel.SetDock(okButton, Dock.Bottom);
        panel.Children.Add(okButton);
        panel.Children.Add(new ScrollViewer
        {
            Margin = new Thickness(0, 0, 0, 12),
            Content = new SelectableTextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap
            }
        });

        var window = new Window
        {
            Title = title,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            Content = panel
        };
        okButton.Click += (_, _) => window.Close();
        window.Closed += (_, _) => tcs.TrySetResult();
        LinuxStartupNotification.ApplyBeforeShow(window);
        window.Show();
        window.Activate();
        return tcs.Task;
    }
}
