using System.Windows;
using WiFiGuard.Core;

namespace WiFiGuard.Desktop;

public partial class SettingsWindow : Window
{
    private readonly DesktopSettings original;
    public DesktopSettings? Result { get; private set; }
    public SettingsWindow(DesktopSettings settings)
    { InitializeComponent(); original = settings; Fill(settings); }

    private void Fill(DesktopSettings s)
    {
        IntervalInput.Text = s.IntervalSeconds.ToString(); TimeoutInput.Text = s.TimeoutSeconds.ToString();
        AutoRecoveryCheck.IsChecked = s.AutomaticRecovery; AutoStartCheck.IsChecked = s.AutoStart;
        MonitoringCheck.IsChecked = s.StartMonitoring; BackgroundCheck.IsChecked = s.RunInBackground;
        MinimizeCheck.IsChecked = s.MinimizeToTray; StartHiddenCheck.IsChecked = s.StartMinimized;
        NotificationCheck.IsChecked = s.Notifications;
    }
    private void DefaultsClick(object sender, RoutedEventArgs e) => Fill(new DesktopSettings());
    internal void SmokeSave()
    {
        IntervalInput.Text = "120"; TimeoutInput.Text = "7"; BackgroundCheck.IsChecked = false;
        SaveClick(this, new());
    }
    private void SaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(IntervalInput.Text, out int interval) || !int.TryParse(TimeoutInput.Text, out int timeout))
                throw new InvalidDataException("检测间隔和超时请填写整数。");
            Result = (original with
            {
                IntervalSeconds = interval, TimeoutSeconds = timeout, AutomaticRecovery = AutoRecoveryCheck.IsChecked == true,
                AutoStart = AutoStartCheck.IsChecked == true, StartMonitoring = MonitoringCheck.IsChecked == true,
                RunInBackground = BackgroundCheck.IsChecked == true, MinimizeToTray = MinimizeCheck.IsChecked == true,
                StartMinimized = StartHiddenCheck.IsChecked == true, Notifications = NotificationCheck.IsChecked == true
            }).Validated();
            DialogResult = true;
        }
        catch (InvalidDataException ex) { System.Windows.MessageBox.Show(this, ex.Message, "请检查设置"); }
    }
}
