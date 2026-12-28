using System.Windows;

namespace AutoFanTuner.App;

public partial class App : System.Windows.Application
{
    public static event Action? EmergencyCleanupRequested;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, _) => TriggerEmergencyCleanup();
        DispatcherUnhandledException += (_, args) =>
        {
            TriggerEmergencyCleanup();
            System.Windows.MessageBox.Show($"程序遇到未预期异常，已安全停止负载并归还风扇控制权：\n{args.Exception.Message}",
                "AutoFan Tuner 安全保护", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        TriggerEmergencyCleanup();
        base.OnExit(e);
    }

    private static void TriggerEmergencyCleanup()
    {
        try { EmergencyCleanupRequested?.Invoke(); } catch { }
    }
}
