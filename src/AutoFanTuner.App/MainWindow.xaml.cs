using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using AutoFanTuner.App.Bridge;

namespace AutoFanTuner.App;

public partial class MainWindow : Window
{
    private WebViewBridge? _bridge;
    private System.Windows.Forms.NotifyIcon? _notifyIcon;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => EnableLightTitleBar();
        Activated += (_, _) => StopTaskbarFlash();
        Loaded += MainWindow_Loaded;
        App.EmergencyCleanupRequested += () => _bridge?.EmergencyShutdown();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            InitSystemTrayNotifier();

            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AutoFanTuner", "WebView2Data");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await WebView.EnsureCoreWebView2Async(env);

            var core = WebView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            // Map wwwroot to a trusted virtual HTTPS host so WebView2's native WebRTC works seamlessly
            var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            core.SetVirtualHostNameToFolderMapping(
                "app.autofan.local",
                wwwroot,
                CoreWebView2HostResourceAccessKind.Allow);

            _bridge = new WebViewBridge(
                core,
                Dispatcher,
                wwwroot,
                onNotifyAttention: (title, body) => Dispatcher.BeginInvoke(() => AlertUserAttention(title, body)),
                onClearAttention: () => Dispatcher.BeginInvoke(StopTaskbarFlash));
            core.WebMessageReceived += (_, args) => _bridge.HandleWebMessage(args.WebMessageAsJson);

            core.Navigate("https://app.autofan.local/index.html");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"初始化系统 WebView2 失败，请确认 Windows Edge WebView2 Runtime 已安装：\n{ex.Message}",
                "AutoFan Tuner", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InitSystemTrayNotifier()
    {
        try
        {
            Icon? appIcon = null;
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                appIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);

            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = appIcon ?? SystemIcons.Information,
                Text = "AutoFan Tuner",
                Visible = false
            };
            _notifyIcon.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(BringWindowToFront);
        }
        catch { }
    }

    private void BringWindowToFront()
    {
        try
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }
        catch { }
    }

    private void AlertUserAttention(string title, string body)
    {
        FlashTaskbar();
        try
        {
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = true;
                _notifyIcon.ShowBalloonTip(8000, title, body, System.Windows.Forms.ToolTipIcon.Info);
            }
        }
        catch { }
    }

    private void FlashTaskbar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = IsActive ? FLASHW_TRAY : (FLASHW_ALL | FLASHW_TIMERNOFG),
                uCount = IsActive ? 6u : 0u,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }
        catch { }
    }

    private void StopTaskbarFlash()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FLASHW_STOP,
                uCount = 0,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }
        catch { }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _bridge?.RequestEmergencyStop();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopTaskbarFlash();
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _bridge?.Dispose();
    }

    private void EnableLightTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int useDark = 0; // Material 3 Light title bar
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        }
        catch { }
    }

    private const uint FLASHW_STOP = 0;
    private const uint FLASHW_CAPTION = 1;
    private const uint FLASHW_TRAY = 2;
    private const uint FLASHW_ALL = FLASHW_CAPTION | FLASHW_TRAY;
    private const uint FLASHW_TIMERNOFG = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
