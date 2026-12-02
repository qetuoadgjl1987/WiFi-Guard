using System.Windows;
using WiFiGuard.Core;

namespace WiFiGuard.Desktop;

public partial class SettingsWindow : Window
{
    private readonly DesktopSettings original;
    public DesktopSettings? Result { get; private set; }
    public SettingsWindow(DesktopSettings settings)
    {
        InitializeComponent(); original = settings; ThemeInput.ItemsSource = DesktopThemes.Choices;
        ScaleInput.ItemsSource = new[] { 85, 100, 115, 125 }; FontInput.ItemsSource = Enumerable.Range(12, 7);
        Fill(settings); AppearanceManager.SizeWindow(this, 650, 780, settings.UiScalePercent);
    }

    private void Fill(DesktopSettings s)
    {
        IntervalInput.Text = s.IntervalSeconds.ToString(); TimeoutInput.Text = s.TimeoutSeconds.ToString();
        AutoRecoveryCheck.IsChecked = s.AutomaticRecovery; AutoStartCheck.IsChecked = s.AutoStart;
        MonitoringCheck.IsChecked = s.StartMonitoring; BackgroundCheck.IsChecked = s.RunInBackground;
        MinimizeCheck.IsChecked = s.MinimizeToTray; StartHiddenCheck.IsChecked = s.StartMinimized;
        NotificationCheck.IsChecked = s.Notifications;
        ThemeInput.SelectedValue = s.Theme;
        ScaleInput.SelectedItem = s.UiScalePercent; FontInput.SelectedItem = s.FontSize;
    }
    private void DefaultsClick(object sender, RoutedEventArgs e) => Fill(new DesktopSettings());
    internal void SmokeSave()
    {
        IntervalInput.Text = "120"; TimeoutInput.Text = "7"; BackgroundCheck.IsChecked = false; ThemeInput.SelectedValue = "Dark";
        ScaleInput.SelectedItem = 115; FontInput.SelectedItem = 16;
        CheckThemeCaption();
        SaveClick(this, new());
    }
    internal void CheckThemeCaption()
    {
        ThemeInput.UpdateLayout();
        string label = ((DesktopThemeChoice)ThemeInput.SelectedItem).Label;
        if (!MainWindow.Descendants(ThemeInput).OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text == label))
            throw new InvalidOperationException("设置中的主题名称没有正确显示。");
    }
    internal void CheckScrolling()
    {
        OptionsScroll.ScrollToHome(); UpdateLayout();
        var bar = (System.Windows.Controls.Primitives.ScrollBar)OptionsScroll.Template.FindName("PART_VerticalScrollBar", OptionsScroll);
        System.Windows.Controls.Primitives.ScrollBar.PageDownCommand.Execute(null, bar); UpdateLayout();
        if (OptionsScroll.VerticalOffset <= 0) throw new InvalidOperationException($"滚动条翻页命令未生效：范围 {OptionsScroll.ScrollableHeight}，滑块 {bar.Value}/{bar.Maximum}，可执行 {System.Windows.Controls.Primitives.ScrollBar.PageDownCommand.CanExecute(null, bar)}。");
        OptionsScroll.ScrollToEnd(); UpdateLayout();
        if (OptionsScroll.ScrollableHeight <= 0 || OptionsScroll.VerticalOffset <= 0)
            throw new InvalidOperationException("设置滚动无法到达底部。");
        MainWindow.CheckScrollbars(OptionsScroll);
        OptionsScroll.ScrollToHome(); UpdateLayout();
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
                StartMinimized = StartHiddenCheck.IsChecked == true, Notifications = NotificationCheck.IsChecked == true,
                Theme = (string?)ThemeInput.SelectedValue ?? "EyeCare",
                UiScalePercent = (int?)ScaleInput.SelectedItem ?? original.UiScalePercent,
                FontSize = (int?)FontInput.SelectedItem ?? original.FontSize
            }).Validated();
            DialogResult = true;
        }
        catch (InvalidDataException ex) { System.Windows.MessageBox.Show(this, ex.Message, "请检查设置"); }
    }
}
