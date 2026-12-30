using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentCollab.Server.Models;
using Microsoft.Web.WebView2.Core;

namespace ChorusCode.Desktop;

public partial class MainWindow : Window
{
    private readonly string _serverUrl;
    private readonly string _dataDir;
    private readonly Task _initTask;
    private readonly string _session;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<bool>? _onMinimizedToTray;
    private readonly Func<string, Task<CoreWebView2Environment>> _createWebViewEnvironment;

    private bool _webViewReady;
    private bool _webViewInitializing;
    private bool _webViewEventsConfigured;
    private bool _forceExit;
    private bool _isClosing;
    private bool _isClosed;
    private bool Exiting => _forceExit || _isClosing || _isClosed;
    private bool _trayTipShown;
    private HwndSource? _hwndSource;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 0x02;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint AbmGetState = 0x00000004;
    private const uint AbmGetTaskbarPos = 0x00000005;
    private const int AbsAutohide = 0x00000001;
    private const uint AbeLeft = 0;
    private const uint AbeTop = 1;
    private const uint AbeRight = 2;
    private const uint AbeBottom = 3;
    private const int HrErrorBusy = unchecked((int)0x800700AA);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public NativeRect rc;
        public IntPtr lParam;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint dwMessage, ref AppBarData pData);

    public MainWindow(
        string serverUrl,
        string dataDir,
        string session,
        Task initTask,
        Func<AppSettings> getSettings,
        Action<bool>? onMinimizedToTray = null,
        Func<string, Task<CoreWebView2Environment>>? createWebViewEnvironment = null)
    {
        _serverUrl = serverUrl;
        _dataDir = dataDir;
        _initTask = initTask;
        _session = session;
        _getSettings = getSettings;
        _onMinimizedToTray = onMinimizedToTray;
        _createWebViewEnvironment = createWebViewEnvironment
            ?? (userDataFolder => CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder));

        InitializeComponent();
        ConfigureWebView();
        TryLoadWindowIcon();
        Loaded += OnLoadedAsync;
        StateChanged += OnWindowStateChanged;
    }

    private void ConfigureWebView()
    {
        WebView.CreationProperties = new Microsoft.Web.WebView2.Wpf.CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(_dataDir, "webview2")
        };
        WebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(4, 5, 7);
    }

    private void TryLoadWindowIcon()
    {
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "choruscode.ico");
            if (File.Exists(icoPath))
            {
                Icon = BitmapFrame.Create(new Uri(icoPath, UriKind.Absolute));
            }
        }
        catch
        {
            // Ignore icon load errors
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int useDark = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _webViewReady = false;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        try { WebView?.Dispose(); } catch { }
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            ApplyWorkAreaMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ApplyWorkAreaMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var rcWork = monitorInfo.rcWork;
        var rcMonitor = monitorInfo.rcMonitor;
        var maxLeft = rcWork.Left - rcMonitor.Left;
        var maxTop = rcWork.Top - rcMonitor.Top;
        var maxWidth = rcWork.Right - rcWork.Left;
        var maxHeight = rcWork.Bottom - rcWork.Top;

        if (rcWork.Left == rcMonitor.Left &&
            rcWork.Top == rcMonitor.Top &&
            rcWork.Right == rcMonitor.Right &&
            rcWork.Bottom == rcMonitor.Bottom)
        {
            var abd = new AppBarData { cbSize = Marshal.SizeOf<AppBarData>() };
            var state = SHAppBarMessage(AbmGetState, ref abd);
            if (((int)state & AbsAutohide) != 0)
            {
                if (SHAppBarMessage(AbmGetTaskbarPos, ref abd) != UIntPtr.Zero)
                {
                    switch (abd.uEdge)
                    {
                        case AbeLeft:
                            maxLeft += 1;
                            maxWidth -= 1;
                            break;
                        case AbeTop:
                            maxTop += 1;
                            maxHeight -= 1;
                            break;
                        case AbeRight:
                            maxWidth -= 1;
                            break;
                        case AbeBottom:
                            maxHeight -= 1;
                            break;
                    }
                }
                else
                {
                    maxHeight -= 1;
                }
            }
        }

        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        mmi.ptMaxPosition = new NativePoint { X = maxLeft, Y = maxTop };
        mmi.ptMaxSize = new NativePoint { X = Math.Max(1, maxWidth), Y = Math.Max(1, maxHeight) };
        if (mmi.ptMaxTrackSize.X > 0)
            mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, mmi.ptMaxSize.X);
        if (mmi.ptMaxTrackSize.Y > 0)
            mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, mmi.ptMaxSize.Y);

        var dpi = VisualTreeHelper.GetDpi(this);
        var minTrackX = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        var minTrackY = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        if (mmi.ptMinTrackSize.X < minTrackX) mmi.ptMinTrackSize.X = minTrackX;
        if (mmi.ptMinTrackSize.Y < minTrackY) mmi.ptMinTrackSize.Y = minTrackY;

        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private static void TryAppendLog(string logPath, string line)
    {
        try { File.AppendAllText(logPath, line); } catch { }
    }

    private void CleanupStaleFallbackWebViewFolders()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_dataDir, "webview2-p*"))
            {
                var name = Path.GetFileName(dir);
                if (name is null || !int.TryParse(name["webview2-p".Length..], out var pid))
                    continue;
                if (pid == Environment.ProcessId) continue;

                var alive = false;
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    alive = !proc.HasExited;
                }
                catch
                {
                    alive = false;
                }
                if (!alive)
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private async Task<bool> EnsureWebViewAsync(string folder)
    {
        var env = await _createWebViewEnvironment(folder);
        if (Exiting) return false;
        await WebView.EnsureCoreWebView2Async(env);
        return true;
    }

    private async Task<bool> InitializeWebViewEnvironmentAsync(string logPath)
    {
        CleanupStaleFallbackWebViewFolders();
        var primaryFolder = Path.Combine(_dataDir, "webview2");
        Directory.CreateDirectory(primaryFolder);

        try
        {
            return await EnsureWebViewAsync(primaryFolder);
        }
        catch (COMException ex) when (ex.HResult == HrErrorBusy)
        {
            TryAppendLog(logPath, $"[{DateTimeOffset.Now:O}] WebView2 primary folder busy (0x800700AA), retrying in 450ms...\n");
        }

        await Task.Delay(450);
        if (Exiting) return false;
        try
        {
            return await EnsureWebViewAsync(primaryFolder);
        }
        catch (COMException ex) when (ex.HResult == HrErrorBusy)
        {
            var fallbackFolder = Path.Combine(_dataDir, $"webview2-p{Environment.ProcessId}");
            Directory.CreateDirectory(fallbackFolder);
            TryAppendLog(logPath, $"[{DateTimeOffset.Now:O}] WebView2 primary folder still busy (0x800700AA), falling back to {fallbackFolder}\n");
            return await EnsureWebViewAsync(fallbackFolder);
        }
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        await TryInitializeWebViewAsync();
    }

    private async void OnRetryWebViewClick(object sender, RoutedEventArgs e)
    {
        await TryInitializeWebViewAsync();
    }

    private void OnExitAfterWebViewFailureClick(object sender, RoutedEventArgs e)
    {
        ForceExit();
    }

    private void RecreateFailedWebView()
    {
        RootGrid.Children.Remove(WebView);
        try { WebView.Dispose(); } catch { }
        WebView = new Microsoft.Web.WebView2.Wpf.WebView2();
        RootGrid.Children.Insert(0, WebView);
        _webViewEventsConfigured = false;
        ConfigureWebView();
    }

    private async Task TryInitializeWebViewAsync()
    {
        if (_webViewInitializing || _webViewReady || Exiting) return;
        _webViewInitializing = true;
        RetryWebViewButton.IsEnabled = false;
        WebViewFailurePanel.Visibility = Visibility.Collapsed;
        var logPath = Path.Combine(_dataDir, "desktop.log");
        try
        {
            if (!await InitializeWebViewEnvironmentAsync(logPath) || Exiting) return;
            WebView.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            TryAppendLog(logPath, $"[{DateTimeOffset.Now:O}] WebView2 initialized\n");
            var core = WebView.CoreWebView2;

            if (!_webViewEventsConfigured)
            {
                var settings = WebView.CoreWebView2.Settings;
                settings.IsStatusBarEnabled = false;
                settings.IsZoomControlEnabled = false;
                settings.AreDefaultContextMenusEnabled = true;
                settings.AreDevToolsEnabled = true;

                WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                WebView.CoreWebView2.NavigationCompleted += (_, _) => NotifyWindowState();

                var origin = new Uri(_serverUrl).GetLeftPart(UriPartial.Authority);
                core.NavigationStarting += (_, navigation) =>
                {
                    if (!Uri.TryCreate(navigation.Uri, UriKind.Absolute, out var uri) ||
                        uri.GetLeftPart(UriPartial.Authority) != origin) navigation.Cancel = true;
                };
                core.AddWebResourceRequestedFilter(origin + "/api/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, resource) =>
                {
                    var request = resource.Request;
                    if (Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == origin &&
                        Uri.TryCreate(request.Headers.GetHeader("Referer"), UriKind.Absolute, out var from) &&
                        from.GetLeftPart(UriPartial.Authority) == origin)
                        request.Headers.SetHeader("X-Chorus-Session", _session);
                };
                _webViewEventsConfigured = true;
            }
            _webViewReady = true;
            core.Navigate(_serverUrl);
            TryAppendLog(logPath, $"[{DateTimeOffset.Now:O}] Navigated to {_serverUrl}\n");
            try { await _initTask; }
            catch (Exception ex) { TryAppendLog(logPath, $"智能体探测失败。{ex.Message}\n"); }
        }
        catch (Exception ex)
        {
            _webViewReady = false;
            if (Exiting) return;
            TryAppendLog(logPath, $"[{DateTimeOffset.Now:O}] WebView2 ERROR: {ex}\n");
            RecreateFailedWebView();
            WebViewFailureText.Text =
                $"WebView2 初始化失败，请确认本机已安装 Microsoft Edge WebView2 Runtime。\n\n{ex.Message}";
            WebViewFailurePanel.Visibility = Visibility.Visible;
        }
        finally
        {
            _webViewInitializing = false;
            if (!Exiting)
            {
                RetryWebViewButton.IsEnabled = true;
                if (WebViewFailurePanel.Visibility == Visibility.Visible)
                    RetryWebViewButton.Focus();
            }
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) || source.GetLeftPart(UriPartial.Authority) != new Uri(_serverUrl).GetLeftPart(UriPartial.Authority)) return;
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            switch (typeProp.GetString())
            {
                case "window-drag":
                    StartNativeDrag();
                    break;
                case "window-minimize":
                    WindowState = WindowState.Minimized;
                    break;
                case "window-toggle-max":
                    ToggleMaximize();
                    break;
                case "window-close":
                    HandleUserCloseRequest();
                    break;
            }
        }
        catch
        {
            // Ignore malformed web messages
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        RootGrid.Margin = new Thickness(0);
        NotifyWindowState();
    }

    private void NotifyWindowState()
    {
        var isMax = WindowState == WindowState.Maximized ? "true" : "false";
        ExecuteWebScript($"window.__chorusWindowState && window.__chorusWindowState({isMax})");
    }

    public void StartNativeDrag()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        _ = SendMessage(hwnd, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
    }

    public bool ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        return WindowState == WindowState.Maximized;
    }

    public string HandleUserCloseRequest()
    {
        return HandleCloseRequest(fromWindowClosing: false) ?? "exiting";
    }

    private string? HandleCloseRequest(bool fromWindowClosing)
    {
        if (fromWindowClosing)
        {
            if (_forceExit || !_webViewReady) return null;
        }
        else if (Exiting)
        {
            return "exiting";
        }

        var action = CloseActions.Normalize(_getSettings().CloseAction);
        switch (action)
        {
            case CloseActions.Minimize:
                HideToTray();
                return "minimized";
            case CloseActions.Exit when fromWindowClosing:
                return null;
            case CloseActions.Exit:
                _ = Dispatcher.BeginInvoke(ForceExit);
                return "exiting";
            default:
                RestoreFromTray();
                PromptCloseInUi();
                return "prompt";
        }
    }

    public void HideToTray()
    {
        if (Exiting) return;
        Hide();
        var showTip = !_trayTipShown && _getSettings().ShowTrayNotifications;
        if (showTip)
        {
            _trayTipShown = true;
        }
        _onMinimizedToTray?.Invoke(showTip);
    }

    public void RestoreFromTray()
    {
        if (Exiting) return;
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void OpenSettingsInUi()
    {
        RestoreFromTray();
        ExecuteWebScript("window.__chorusOpenSettings && window.__chorusOpenSettings()");
    }

    public void JumpToConversationInUi(string? conversationId)
    {
        RestoreFromTray();
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            var encoded = JsonSerializer.Serialize(conversationId);
            ExecuteWebScript($"window.__chorusJumpConversation && window.__chorusJumpConversation({encoded})");
        }
    }

    public void PromptCloseInUi()
    {
        ExecuteWebScript("window.__chorusRequestClosePrompt && window.__chorusRequestClosePrompt()");
    }

    private void ExecuteWebScript(string script)
    {
        if (_webViewReady && !Exiting && WebView.CoreWebView2 is { } core)
            _ = core.ExecuteScriptAsync(script);
    }

    public void ForceExit()
    {
        if (Exiting) return;
        _forceExit = true;
        try { Close(); }
        catch (Exception ex)
        {
            _isClosing = _forceExit = false;
            TryAppendLog(Path.Combine(_dataDir, "desktop.log"), $"[{DateTimeOffset.Now:O}] Close failed: {ex.Message}\n");
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (HandleCloseRequest(fromWindowClosing: true) is { } result)
        {
            e.Cancel = true;
            if (result == "minimized")
                TryAppendLog(Path.Combine(_dataDir, "desktop.log"), $"[{DateTimeOffset.Now:O}] Minimized to tray\n");
            base.OnClosing(e);
            return;
        }

        if (_isClosing) return;
        _isClosing = true;
        TryAppendLog(Path.Combine(_dataDir, "desktop.log"), $"[{DateTimeOffset.Now:O}] MainWindow OnClosing (exiting)\n");
        base.OnClosing(e);
        if (e.Cancel)
        {
            _isClosing = false;
            _forceExit = false;
        }
    }
}
