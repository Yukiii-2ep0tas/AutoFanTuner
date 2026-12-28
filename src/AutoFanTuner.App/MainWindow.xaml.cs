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

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += MainWindow_Loaded;
        App.EmergencyCleanupRequested += () => _bridge?.EmergencyShutdown();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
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

            _bridge = new WebViewBridge(core, Dispatcher, wwwroot);
            core.WebMessageReceived += (_, args) => _bridge.HandleWebMessage(args.WebMessageAsJson);

            core.Navigate("https://app.autofan.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"初始化系统 WebView2 失败，请确认 Windows Edge WebView2 Runtime 已安装：\n{ex.Message}",
                "AutoFan Tuner", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _bridge?.RequestEmergencyStop();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _bridge?.Dispose();
    }

    private void EnableDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int useDark = 0; // Material 3 Light title bar
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
