using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using TokenSnip.App.Services;
using TokenSnip.App.ViewModels;
using TokenSnip.App.Views;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Services;
using TokenSnip.Platform;

namespace TokenSnip.App;

public sealed partial class App : Application
{
    private ISecureEphemeralStore? _ephemeralStore;
    private IGlobalHotkeyService? _globalHotkeyService;
    private MainWindowViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var (store, ocr, capture) = PlatformServiceFactory.CreateDefault();
        _ephemeralStore = store;

        // Enforce privacy hygiene immediately on startup: clear any stray ephemeral capture files.
        SafePurgeStore();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            _mainWindow = mainWindow;
            var clipboardService = new AvaloniaClipboardService(() => TopLevel.GetTopLevel(mainWindow));
            var compactor = TokenSnipPipeline.CreateDefaultCompactor();

            _mainViewModel = new MainWindowViewModel(
                ocr,
                capture,
                compactor,
                clipboardService,
                store,
                mainWindow);

            mainWindow.DataContext = _mainViewModel;
            desktop.MainWindow = mainWindow;

            SetupGlobalHotkey();
            SetupTrayIcon(desktop);

            desktop.ShutdownRequested += (_, _) => CleanupOnExit();
            desktop.Exit += (_, _) => CleanupOnExit();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => SafePurgeStore();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupGlobalHotkey()
    {
        var hotkey = PlatformServiceFactory.CreateGlobalHotkeyService();
        _globalHotkeyService = hotkey;

        var registered = hotkey.TryRegister();
        _mainViewModel?.ConfigureGlobalHotkeyStatus(hotkey.ShortcutDisplay, registered, hotkey.StatusNote);

        if (registered)
        {
            hotkey.HotkeyPressed += (_, _) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_mainViewModel is not null)
                    {
                        _ = _mainViewModel.SnipRegionCommand.ExecuteAsync(null);
                    }
                });
            };
        }
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var shortcut = _globalHotkeyService?.ShortcutDisplay ?? (OperatingSystem.IsMacOS() ? "⌥⇧S" : "Alt+Shift+S");
            var menu = new NativeMenu();

            var snipRegionItem = new NativeMenuItem($"New Region Snip ({shortcut})");
            snipRegionItem.Click += (_, _) =>
            {
                if (_mainViewModel is not null)
                    _ = _mainViewModel.SnipRegionCommand.ExecuteAsync(null);
            };
            menu.Add(snipRegionItem);

            var snipWindowItem = new NativeMenuItem("Capture Window");
            snipWindowItem.Click += (_, _) =>
            {
                if (_mainViewModel is not null)
                    _ = _mainViewModel.SnipWindowCommand.ExecuteAsync(null);
            };
            menu.Add(snipWindowItem);

            var snipScreenItem = new NativeMenuItem("Capture Full Screen");
            snipScreenItem.Click += (_, _) =>
            {
                if (_mainViewModel is not null)
                    _ = _mainViewModel.SnipFullScreenCommand.ExecuteAsync(null);
            };
            menu.Add(snipScreenItem);

            var pasteItem = new NativeMenuItem("Paste from Clipboard");
            pasteItem.Click += (_, _) =>
            {
                BringMainWindowToFront();
                if (_mainViewModel is not null)
                    _ = _mainViewModel.PasteFromClipboardCommand.ExecuteAsync(null);
            };
            menu.Add(pasteItem);

            menu.Add(new NativeMenuItemSeparator());

            var showItem = new NativeMenuItem("Show TokenSnip");
            showItem.Click += (_, _) => BringMainWindowToFront();
            menu.Add(showItem);

            var quitItem = new NativeMenuItem("Quit TokenSnip");
            quitItem.Click += (_, _) => desktop.Shutdown();
            menu.Add(quitItem);

            using var iconStream = AssetLoader.Open(new Uri("avares://TokenSnip.App/Assets/tokensnip-icon.png"));
            var tray = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = $"TokenSnip — Press {shortcut} to Snip",
                Menu = menu,
                IsVisible = true
            };

            tray.Clicked += (_, _) => BringMainWindowToFront();
            _trayIcon = tray;
            TrayIcon.SetIcons(this, [tray]);
        }
        catch
        {
            // Tray icon is optional; never block app startup if OS tray host is unavailable.
        }
    }

    private void BringMainWindowToFront()
    {
        if (_mainWindow is null)
            return;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
    }

    private void CleanupOnExit()
    {
        try
        {
            _globalHotkeyService?.Dispose();
            _globalHotkeyService = null;
        }
        catch
        {
            // Best-effort cleanup.
        }

        try
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
        catch
        {
            // Best-effort cleanup.
        }

        try
        {
            _mainViewModel?.Dispose();
        }
        catch
        {
            // Best-effort cleanup during shutdown.
        }

        SafePurgeStore();
    }

    private void SafePurgeStore()
    {
        try
        {
            _ephemeralStore?.PurgeAll();
        }
        catch
        {
            // Never crash startup or shutdown if ephemeral directory is locked or already deleted.
        }
    }
}
