using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using AgentCollab.Server;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace ChorusCode.Desktop;

public partial class App : System.Windows.Application
{
    private WebApplication? _webApp;
    private MainWindow? _mainWindow;
    private WinForms.NotifyIcon? _notifyIcon;
    private string _dataDir = string.Empty;
    private string? _lastNotifiedConversationId;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _shutdownEvent;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _dataDir = Environment.GetEnvironmentVariable("CHORUSCODE_DATA_DIR")
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ChorusCode",
                    "data");
            Directory.CreateDirectory(_dataDir);

            var normDir = Path.GetFullPath(_dataDir).TrimEnd('\\', '/').ToLowerInvariant();
            var dirHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normDir)))[..16];
            var mutexName = $"Local\\ChorusCode.SingleInstance.{dirHash}";
            var eventName = $"Local\\ChorusCode.Activate.{dirHash}";

            _singleInstanceMutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(eventName);
                    existingEvent.Set();
                }
                catch
                {
                    // Existing instance may be starting up or shutting down
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            _shutdownEvent = new ManualResetEventSlim(false);
            var logPath = Path.Combine(_dataDir, "desktop.log");
            File.WriteAllText(logPath, $"[{DateTimeOffset.Now:O}] Starting...\n");

            var activateThread = new Thread(() =>
            {
                try
                {
                    var handles = new WaitHandle[] { _activateEvent, _shutdownEvent.WaitHandle };
                    while (!_shutdownEvent.IsSet)
                    {
                        var signaled = WaitHandle.WaitAny(handles);
                        if (signaled != 0) break;
                        try
                        {
                            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] Activated existing instance via second launch\n");
                        }
                        catch
                        {
                            // Best-effort activation log
                        }
                        _ = Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
                    }
                }
                catch
                {
                    // Listener exits cleanly on shutdown
                }
            })
            {
                IsBackground = true,
                Name = "ChorusCode.ActivateListener"
            };
            activateThread.Start();

            var bridge = new DesktopHostBridge(this);

            var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _webApp = ServerHost.CreateWebApplication(
                args: ["--urls", "http://127.0.0.1:0"],
                dataDirectory: _dataDir,
                contentRootPath: AppContext.BaseDirectory,
                desktopBridge: bridge, desktopSession: session);

            await _webApp.StartAsync();

            var server = _webApp.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            var serverUrl = addresses?.FirstOrDefault() ?? "http://127.0.0.1:5188";
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] Server started at {serverUrl}\n");

            var db = _webApp.Services.GetRequiredService<AppDatabase>();
            var initTask = Task.Run(() => ServerHost.InitializeAsync(_webApp));

            InitializeTrayIcon();

            _mainWindow = new MainWindow(
                serverUrl,
                _dataDir,
                session,
                initTask,
                getSettings: () => db.GetAppSettings(),
                onMinimizedToTray: ShowTrayBalloonTip);

            MainWindow = _mainWindow;
            _mainWindow.Show();
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] MainWindow shown, title={_mainWindow.Title}\n");
        }
        catch (Exception ex)
        {
            var logDir = string.IsNullOrEmpty(_dataDir)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ChorusCode", "data")
                : _dataDir;
            var logPath = Path.Combine(logDir, "desktop.log");
            Directory.CreateDirectory(logDir);
            try { File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] ERROR: {ex}\n"); } catch { }
            System.Windows.MessageBox.Show(
                $"ChorusCode 启动失败：\n{ex.Message}",
                "ChorusCode 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void InitializeTrayIcon()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "choruscode.ico");
        System.Drawing.Icon? icon = null;
        try
        {
            if (File.Exists(icoPath))
            {
                icon = new System.Drawing.Icon(icoPath);
            }
        }
        catch
        {
            icon = null;
        }

        var menu = new WinForms.ContextMenuStrip();
        var itemShow = new WinForms.ToolStripMenuItem("显示 ChorusCode", null, (_, _) =>
            Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray()));
        itemShow.Font = new System.Drawing.Font(itemShow.Font, System.Drawing.FontStyle.Bold);

        var itemSettings = new WinForms.ToolStripMenuItem("打开设置...", null, (_, _) =>
            Dispatcher.Invoke(() => _mainWindow?.OpenSettingsInUi()));

        var itemExit = new WinForms.ToolStripMenuItem("退出 ChorusCode", null, (_, _) =>
            Dispatcher.Invoke(() => _mainWindow?.ForceExit()));

        menu.Items.Add(itemShow);
        menu.Items.Add(itemSettings);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(itemExit);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = "ChorusCode — 多智能体协同工作台",
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
            {
                Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray());
            }
        };
        _notifyIcon.DoubleClick += (_, _) =>
            Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray());
        _notifyIcon.BalloonTipClicked += (_, _) =>
            Dispatcher.Invoke(() => _mainWindow?.JumpToConversationInUi(_lastNotifiedConversationId));
    }

    private void ShowBackgroundNotification(string title, string message, string? conversationId)
    {
        if (_notifyIcon is null || _webApp is null) return;
        try
        {
            var db = _webApp.Services.GetRequiredService<AppDatabase>();
            if (!db.GetAppSettings().NotifyOnTurnComplete) return;

            Dispatcher.Invoke(() =>
            {
                if (_mainWindow is not null &&
                    _mainWindow.IsVisible &&
                    _mainWindow.WindowState != WindowState.Minimized &&
                    _mainWindow.IsActive)
                {
                    return;
                }
                _lastNotifiedConversationId = conversationId;
                _notifyIcon.ShowBalloonTip(3200, title, message, WinForms.ToolTipIcon.Info);
            });
        }
        catch
        {
            // Ignore tray notification error
        }
    }

    private void ShowTrayBalloonTip(bool shouldShow)
    {
        if (!shouldShow || _notifyIcon is null) return;
        try
        {
            _notifyIcon.ShowBalloonTip(
                2200,
                "ChorusCode 已最小化到托盘",
                "协同服务仍在后台运行，点击右下角托盘图标可随时恢复。",
                WinForms.ToolTipIcon.None);
        }
        catch
        {
            // Ignore balloon notification failure on restricted environments
        }
    }

    private Task<string?> PickFolderOnUiThreadAsync()
    {
        return Dispatcher.InvokeAsync(() =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = "选择项目工作目录",
                Multiselect = false
            };
            var owner = _mainWindow is { IsVisible: true } ? _mainWindow : null;
            return dlg.ShowDialog(owner) == true ? dlg.FolderName : null;
        }).Task;
    }

    private Task<string?> PickFileOnUiThreadAsync(string? filter = null)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择 CLI 可执行文件",
                Filter = string.IsNullOrWhiteSpace(filter)
                    ? "CLI 可执行文件 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*"
                    : filter,
                CheckFileExists = true
            };
            var owner = _mainWindow is { IsVisible: true } ? _mainWindow : null;
            return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
        }).Task;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _shutdownEvent?.Set();
        }
        catch
        {
            // Ignore shutdown signal errors
        }

        if (_notifyIcon is not null)
        {
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            catch
            {
                // Best-effort tray cleanup
            }
            _notifyIcon = null;
        }

        if (_webApp is not null)
        {
            try
            {
                _webApp.Services.GetService<GroupChatOrchestrator>()?.StopAll();
                _webApp.Services.GetService<AcpAgentDriver>()?.Dispose();
                var app = _webApp;
                _webApp = null;
                Task.Run(async () =>
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                    await app.StopAsync(cts.Token);
                    await app.DisposeAsync();
                }).Wait(1200);
            }
            catch
            {
                // Best-effort cleanup on app shutdown
            }
        }

        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;
        try { _shutdownEvent?.Dispose(); } catch { }
        _shutdownEvent = null;
        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
        base.OnExit(e);
    }

    private sealed class DesktopHostBridge(App app) : IDesktopHostBridge
    {
        public Task<string?> PickFolderAsync() => app.PickFolderOnUiThreadAsync();
        public Task<string?> PickFileAsync(string? filter = null) => app.PickFileOnUiThreadAsync(filter);

        public void MinimizeWindow() =>
            app.Dispatcher.Invoke(() =>
            {
                if (app._mainWindow is not null)
                {
                    app._mainWindow.WindowState = WindowState.Minimized;
                }
            });

        public bool ToggleMaximizeWindow() =>
            app.Dispatcher.Invoke(() => app._mainWindow?.ToggleMaximize() ?? false);

        public string RequestCloseWindow() =>
            app.Dispatcher.Invoke(() => app._mainWindow?.HandleUserCloseRequest() ?? "exiting");

        public void HideToTray() =>
            app.Dispatcher.Invoke(() => app._mainWindow?.HideToTray());

        public void QuitApplication() =>
            app.Dispatcher.Invoke(() => app._mainWindow?.ForceExit());

        public void StartWindowDrag() =>
            app.Dispatcher.Invoke(() => app._mainWindow?.StartNativeDrag());

        public void ShowNotification(string title, string message, string? conversationId = null) =>
            app.ShowBackgroundNotification(title, message, conversationId);

        public bool OpenPathInExplorer(string path)
        {
            try
            {
                var target = path;
                if (File.Exists(target))
                {
                    target = Path.GetDirectoryName(target) ?? target;
                }
                if (!Directory.Exists(target)) return false;
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"")
                {
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
