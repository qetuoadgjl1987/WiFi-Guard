using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Interop;
using WiFiGuard.Core;
using WiFiGuard.Windows;
using Forms = System.Windows.Forms;

namespace WiFiGuard.Desktop;

public sealed class WebsiteRow(string website) : INotifyPropertyChanged
{
    public string Website { get; } = website;
    public string Host => new Uri(Website).Host;
    public string Status { get; private set; } = "待检测";
    public string Timing { get; private set; } = "—";
    private bool? reachable;
    public Brush StatusBrush => ThemeManager.Brush(reachable == true ? "AccentBrush" : reachable == false ? "WarningBrush" : "MutedBrush");
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Update(WebsiteCheck result)
    {
        Status = result.Reachable ? "● 可访问" : "● 不可达";
        Timing = result.Reachable ? $"{result.ElapsedMilliseconds} ms · {result.Detail}" : result.Detail;
        reachable = result.Reachable;
        PropertyChanged?.Invoke(this, new(null));
    }
    public void RefreshTheme() => PropertyChanged?.Invoke(this, new(nameof(StatusBrush)));
}

public partial class MainWindow : Window
{
    private readonly bool preview, readOnly, startup, integrationTest;
    private readonly string? handoff;
    private readonly DesktopSettingsStore store = new();
    private DesktopSettings settings = new();
    private readonly PowerShellRunner runner = new();
    private readonly WebsiteProbe probe = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly ObservableCollection<WebsiteRow> websites = [];
    private readonly ObservableCollection<string> activity = [];
    private readonly OfflineRecoveryTracker workflow = new();
    private Adapter? target;
    private MachineLease? lease;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private System.Drawing.Font? trayFont;
    private Forms.ToolStripMenuItem? trayMonitor;
    private CancellationTokenSource? cycleCancellation;
    private Task currentCycle = Task.CompletedTask;
    private Task currentMutation = Task.CompletedTask;
    private bool initializing = true, busy, scanning, monitoring, exiting, resourcesDisposed, settingSwitch;
    private bool testingTray;
    private bool changingTheme, radioPolling;
    private long radioRevision;
    private DateTime nextRadioRead = DateTime.MinValue;
    private DateTime nextCheck = DateTime.Now;
    private int appliedScale;
    private long settingsRevision;
    private string? lastProfile, loadWarning;
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MainWindow(bool preview = false, bool readOnly = false, bool startup = false, string? handoff = null, bool integrationTest = false)
    {
        this.preview = preview; this.readOnly = readOnly; this.startup = startup; this.handoff = handoff; this.integrationTest = integrationTest;
        InitializeComponent();
        if (!preview)
        {
            try { settings = store.Load(); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            { loadWarning = "原设置文件无法读取，暂用默认值；保存设置前请检查备份。"; settings = new() { AutomaticRecovery = false }; }
        }
        if (integrationTest) settings = settings with { RunInBackground = true, Notifications = false, StartMonitoring = false, StartMinimized = false };
        ApplyTheme();
        ApplyAppearance();
        WebsitesList.ItemsSource = websites; ActivityList.ItemsSource = activity;
        ReplaceWebsites();
        Loaded += WindowLoaded;
        Closing += WindowClosing;
        StateChanged += (_, _) =>
        { if (!preview && WindowState == WindowState.Minimized && settings.MinimizeToTray) HideToTray(); };
        timer.Tick += (_, _) =>
        {
            UpdateFooter();
            if (monitoring && !busy && !exiting && DateTime.Now >= nextCheck) StartCheck();
            if (!busy && !scanning && !radioPolling && !initializing && !exiting && DateTime.Now >= nextRadioRead)
                _ = SynchronizeRadioAsync();
        };
        if (preview) FillPreview();
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (preview) return;
        try
        {
            CreateTray();
            Elevation.SignalReady(handoff);
            PermissionBanner.Visibility = CanModify ? Visibility.Collapsed : Visibility.Visible;
            if (loadWarning is not null) Log(loadWarning);
            await LoadAdapters();
            if (!readOnly)
            {
                try { settings = settings with { AutoStart = await new AutoStartManager(runner).IsEnabledAsync() }; }
                catch (IOException ex) { Log(ex.Message); }
            }
            initializing = false;
            if (target is not null) AcquireLease();
            if (!readOnly && settings.AutomaticRecovery && !Elevation.IsAdministrator)
            {
                bool transferred = await Authorize();
                if (transferred) return;
            }
            monitoring = settings.StartMonitoring;
            nextCheck = DateTime.Now.AddSeconds(1);
            timer.Start(); UpdateButtons();
            Log(readOnly ? "只读检测模式，不会修改网络或自启动。" : "无线守护已就绪。");
            if ((settings.StartMinimized || startup && settings.StartMinimized) && tray is not null) HideToTray();
            if (target is not null) await RefreshNetworks(true);
            initialized.TrySetResult();
        }
        catch (Exception ex) { initialized.TrySetException(ex); ShowError(ex); initializing = false; timer.Start(); UpdateButtons(); }
    }

    private bool CanModify => !readOnly && Elevation.IsAdministrator;

    private async Task LoadAdapters()
    {
        var catalog = await new AdapterCatalog(runner).ReadAsync(null, lifetime.Token);
        AdapterChoice.ItemsSource = catalog.Adapters;
        var selected = catalog.Adapters.FirstOrDefault(a => a.Identity.InterfaceGuid == settings.AdapterGuid)
            ?? catalog.Adapters.FirstOrDefault();
        AdapterChoice.SelectedItem = selected; target = selected;
        if (selected is not null)
        {
            AdapterDetail.Text = selected.Description;
            settings = settings with { AdapterGuid = selected.Identity.InterfaceGuid };
        }
        else
        {
            AdapterDetail.Text = "没有发现物理无线网卡";
            NetworkEmpty.Text = "请在设备管理器检查无线网卡。";
            SetStatus("未找到无线网卡", "联网检测仍可使用，自动恢复不可用。", false);
        }
    }

    private void AcquireLease()
    {
        lease?.Dispose(); lease = null;
        if (!CanModify || target is null) return;
        lease = new MachineLease(target.Identity.InterfaceGuid);
        if (!lease.Acquired) Log("另一程序持有此网卡，暂不执行 Wi-Fi 修改。");
    }

    private async void AdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || preview || AdapterChoice.SelectedItem is not Adapter adapter) return;
        cycleCancellation?.Cancel(); settingsRevision++;
        target = adapter; lastProfile = null; workflow.Reset(); radioRevision++;
        AdapterDetail.Text = adapter.Description;
        settings = settings with { AdapterGuid = adapter.Identity.InterfaceGuid };
        SaveSettings(); AcquireLease(); nextCheck = DateTime.Now.AddSeconds(1);
        await RefreshNetworks(true);
    }

    private void ReplaceWebsites()
    {
        websites.Clear();
        foreach (string website in settings.Websites) websites.Add(new(website));
        WebsiteCount.Text = $"{websites.Count} 个检测网站";
    }

    private void StartCheck()
    {
        if (!busy && !exiting && !initializing) currentCycle = CheckAsync();
    }

    private async Task CheckAsync()
    {
        busy = true; UpdateButtons();
        cycleCancellation?.Dispose();
        cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        long revision = settingsRevision;
        var currentTarget = target;
        SetStatus("正在检测互联网", $"正在检查 {websites.Count} 个网站…", null);
        try
        {
            var cycle = new DesktopMonitorCycle(probe, workflow);
            var result = await cycle.RunAsync(settings,
                () => monitoring && revision == settingsRevision && !exiting,
                () => CanModify && lease?.Acquired == true && currentTarget is not null &&
                    revision == settingsRevision && target?.Identity == currentTarget.Identity && !exiting,
                step => Recover(currentTarget!, step),
                step =>
                {
                    radioRevision++;
                    string action = step == OfflineRecoveryStep.RestartAdapter ? "重启网卡并打开 Wi-Fi" : "打开 Wi-Fi";
                    SetStatus("正在恢复 Wi-Fi", $"连续第 {workflow.ConsecutiveOffline} 次断网，正在{action}。", false);
                    Log($"连续第 {workflow.ConsecutiveOffline} 次断网：{action}。");
                },
                StopAfterOfflineLimit,
                cycleCancellation.Token);
            if (revision != settingsRevision) return;
            foreach (var check in result.Checks)
                websites.FirstOrDefault(w => w.Website == check.Website)?.Update(check);
            LastCheck.Text = $"上次检测 {DateTime.Now:HH:mm:ss}  ·  {result.Checks.Count(c => c.Reachable)}/{result.Checks.Count} 个网站可达";
            if (result.Online)
            {
                SetStatus("互联网连接正常", "至少一个检测网站可访问，连接正常。", true);
            }
            else if (result.MonitoringStopped)
            {
                string detail = result.Recovery?.Message ?? (!settings.AutomaticRecovery ? "自动恢复未启用，未修改 Wi-Fi。" : "无法打开 Wi-Fi，请检查管理员授权和目标网卡。");
                SetStatus("自动监测已停止", "连续 3 次断网。" + detail + " 可手动重新开启监测。", false);
                Log(detail); Notify("连续 3 次断网，已停止自动监测", detail);
                if (result.RecoveryAttempted) await RefreshNetworks(false);
            }
            else if (result.RecoveryAttempted)
            {
                SetStatus(result.Recovery!.Success ? "Wi-Fi 已重新打开" : "恢复未完成", result.Recovery.Message, false);
                Log(result.Recovery.Message);
                Notify(result.Recovery.Success ? "Wi-Fi 已打开" : "Wi-Fi 恢复未完成", result.Recovery.Message);
                await RefreshNetworks(false);
            }
            else SetStatus("无法连接互联网", !monitoring ? "监测已暂停；本次仅检查。" :
                !CanModify ? "所有网站连接失败；授予管理员权限后可自动恢复。" :
                !settings.AutomaticRecovery ? "所有网站连接失败，自动恢复未开启。" : "所有网站连接失败；暂时无法控制目标网卡。", false);
        }
        catch (OperationCanceledException) { if (!exiting) SetStatus("检测已取消", "稍后将按当前设置重新检测。", null); }
        catch (Exception ex) { ShowError(ex); SetStatus("检测未完成", "请查看最近活动或检查设置。", false); }
        finally
        {
            busy = false; nextCheck = DateTime.Now.AddSeconds(settings.IntervalSeconds);
            UpdateButtons(); UpdateFooter();
        }
    }

    private Task<DesktopActionResult> Recover(Adapter adapter, OfflineRecoveryStep step) =>
        new WifiRecoverySequence(new DesktopWifiDevice(adapter.Identity, runner, () => lastProfile)).RunAsync(step);

    private void StopAfterOfflineLimit()
    {
        monitoring = false;
        Log("连续 3 次检测断网，已关闭自动监测；本轮仅尝试打开 Wi-Fi。");
        UpdateButtons(); UpdateFooter();
    }

    private async Task RefreshNetworks(bool scan)
    {
        if (target is null || scanning || exiting || preview) return;
        var selected = target;
        long revision = radioRevision;
        scanning = true; ScanButton.IsEnabled = false; AdapterChoice.IsEnabled = false;
        ScanInfo.Text = scan ? "正在扫描附近网络…" : "正在读取无线状态…";
        try
        {
            // Disabled adapters are not present in the Native WLAN enumeration.
            var catalog = await new AdapterCatalog(runner).ReadAsync(null, lifetime.Token);
            var adapter = catalog.Adapters.SingleOrDefault(a => a.Identity == selected.Identity);
            if (adapter is null) throw new IOException("无线网卡已移除或身份变化。");
            if (revision != radioRevision || target?.Identity != selected.Identity) return;
            if (!adapter.Enabled)
            {
                SetSwitch(false); NetworksList.ItemsSource = null; NetworkEmpty.Visibility = Visibility.Visible;
                NetworkEmpty.Text = "无线网卡已禁用。打开左侧开关可重新启用。"; ScanInfo.Text = "网卡未启用";
                return;
            }
            var result = await Task.Run(() => DesktopWifi.ReadAsync(selected.Identity.InterfaceGuid, scan, lifetime.Token));
            if (target?.Identity != selected.Identity || revision != radioRevision) return;
            SetSwitch(result.RadioOn);
            NetworksList.ItemsSource = result.Networks;
            NetworkEmpty.Visibility = result.Networks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            NetworkEmpty.Text = result.Message;
            ScanInfo.Text = result.Message;
            LocationButton.Visibility = result.Message.Contains("位置权限") ? Visibility.Visible : Visibility.Collapsed;
            var connected = result.Networks.FirstOrDefault(n => n.Connected);
            if (connected?.Profile.Length > 0) lastProfile = connected.Profile;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        { if (revision == radioRevision) { await SynchronizeRadioAsync(); ScanInfo.Text = ex.Message; NetworkEmpty.Text = "无法读取网络列表，请检查无线服务或权限。"; NetworkEmpty.Visibility = Visibility.Visible; } }
        finally { scanning = false; UpdateButtons(); }
    }

    private void SetSwitch(bool? value)
    {
        settingSwitch = true; WifiSwitch.IsChecked = value;
        WifiSwitch.ToolTip = value is null ? "Windows 状态暂未确认，正在同步" : value == true ? "Wi-Fi 当前已打开" : "Wi-Fi 当前已关闭";
        settingSwitch = false;
    }

    private async Task SynchronizeRadioAsync()
    {
        if (target is null || radioPolling || preview || exiting) return;
        radioPolling = true;
        var selected = target; long revision = radioRevision;
        try
        {
            var state = await DesktopWifi.ReadRadioAsync(selected.Identity.InterfaceGuid, lifetime.Token);
            if (target?.Identity == selected.Identity && revision == radioRevision && !exiting) SetSwitch(state.On);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Administratively disabled adapters disappear from WLAN, but still have a known off state.
            bool? actualOn = null;
            try
            {
                var catalog = await new AdapterCatalog(runner).ReadAsync(null, lifetime.Token);
                if (catalog.Adapters.FirstOrDefault(a => a.Identity == selected.Identity) is { Enabled: false }) actualOn = false;
            }
            catch (Exception) { /* Keep the state unknown; the next scheduled read will retry. */ }
            if (target?.Identity == selected.Identity && revision == radioRevision && !exiting) SetSwitch(actualOn);
        }
        finally { radioPolling = false; nextRadioRead = DateTime.Now.AddSeconds(3); }
    }

    private void ApplyRadioResult(RadioChangeResult result)
    {
        SetSwitch(result.ActualOn);
        ScanInfo.Text = result.Message;
        if (result.ActualOn == false)
        {
            NetworksList.ItemsSource = null; NetworkEmpty.Visibility = Visibility.Visible;
            NetworkEmpty.Text = "Wi-Fi 已关闭";
        }
    }

    private async void WifiToggleClick(object sender, RoutedEventArgs e)
    {
        if (settingSwitch || preview) return;
        bool on = WifiSwitch.IsChecked == true;
        if (!CanModify || lease?.Acquired != true || target is null)
        { await SynchronizeRadioAsync(); Log("请先授予管理员权限并选择可用网卡。"); return; }
        currentMutation = ChangeWifiAsync(on);
        await currentMutation;
    }
    private async Task ChangeWifiAsync(bool on)
    {
        if (target is null) return;
        busy = true; radioRevision++; UpdateButtons();
        try
        {
            var device = new DesktopWifiDevice(target.Identity, runner, () => lastProfile);
            if (on) await device.EnableAdapterAsync();
            var result = await Task.Run(() => DesktopWifi.SetRadioAsync(target.Identity.InterfaceGuid, on, CancellationToken.None));
            ApplyRadioResult(result);
            Log(result.Message);
            if (result.Confirmed && !on) Log("自动恢复开启时，检测断网会重新打开 Wi-Fi。");
            nextCheck = DateTime.Now.AddSeconds(settings.IntervalSeconds);
            if (result.Confirmed && on) await RefreshNetworks(true);
        }
        catch (Exception ex) { await SynchronizeRadioAsync(); ShowError(ex); }
        finally { busy = false; nextRadioRead = DateTime.MinValue; UpdateButtons(); }
    }

    private async void ScanClick(object sender, RoutedEventArgs e) => await RefreshNetworks(true);
    private void CheckClick(object sender, RoutedEventArgs e) { if (!preview) StartCheck(); }
    private void MonitorSwitchClick(object sender, RoutedEventArgs e) => SetMonitoring(MonitorSwitch.IsChecked == true);
    private void ToggleMonitoring() => SetMonitoring(!monitoring);
    private void SetMonitoring(bool enabled)
    {
        if (preview && !testingTray) return;
        monitoring = enabled;
        if (!monitoring) cycleCancellation?.Cancel();
        else { workflow.Reset(); nextCheck = DateTime.Now; }
        Log(monitoring ? "已开始监测。" : "已暂停监测和自动恢复。");
        UpdateButtons(); UpdateFooter();
    }

    private void AddWebsiteClick(object sender, RoutedEventArgs e) => AddWebsite();
    private void WebsiteInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    { if (e.Key == Key.Enter) AddWebsite(); }
    private void AddWebsite()
    {
        try
        {
            string website = DesktopSettings.NormalizeWebsite(WebsiteInput.Text);
            if (websites.Any(w => w.Website.Equals(website, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("这个网站已经在列表中。");
            var updated = (settings with { Websites = [.. settings.Websites, website] }).Validated();
            if (!preview) store.Save(updated);
            settings = updated; websites.Add(new(website));
            WebsiteCount.Text = $"{websites.Count} 个检测网站"; WebsiteInput.Clear();
            settingsRevision++; workflow.Reset(); cycleCancellation?.Cancel(); nextCheck = DateTime.Now.AddSeconds(1);
            Log("已添加检测网站。");
        }
        catch (Exception ex) { ShowError(ex); }
    }
    private void RemoveWebsiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WebsiteRow row }) return;
        RemoveWebsite(row);
    }
    private void RemoveWebsite(WebsiteRow row)
    {
        try
        {
            var updated = (settings with { Websites = settings.Websites.Where(w => w != row.Website).ToArray() }).Validated();
            if (!preview) store.Save(updated);
            settings = updated; websites.Remove(row); settingsRevision++; workflow.Reset(); cycleCancellation?.Cancel();
            WebsiteCount.Text = $"{websites.Count} 个检测网站";
            Log("已删除检测网站。");
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void PingClick(object sender, RoutedEventArgs e) => await RunPing(PingInput.Text);
    private async void WebsitePingClick(object sender, RoutedEventArgs e)
    { if (sender is Button { DataContext: WebsiteRow row }) { PingInput.Text = row.Host; await RunPing(row.Host); } }
    private async Task RunPing(string input)
    {
        if (preview || !PingButton.IsEnabled) return;
        PingButton.IsEnabled = false;
        try
        {
            string host = DesktopSettings.PingHost(input);
            PingOutput.Text = $"正在 Ping {host}，共 4 次…";
            var readings = await DesktopPing.RunAsync(host, lifetime.Token);
            int replies = readings.Count(r => r.Success);
            PingOutput.Text = string.Join(Environment.NewLine, readings.Select(r => r.Message)) +
                $"\n收到 {replies}/4；丢包 {(4 - replies) * 25}%。" + (replies == 0 ? "\n目标可能禁止 ICMP，不代表无法上网。" : "");
            Log($"Ping 测试完成，收到 {replies}/4 次回复。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PingOutput.Text = ex.Message; }
        finally { PingButton.IsEnabled = true; }
    }

    private async void ConnectClick(object sender, RoutedEventArgs e)
    {
        if (preview || sender is not Button { DataContext: WifiNetwork network } || target is null || network.Connected) return;
        if (string.IsNullOrEmpty(network.Profile)) { OpenSystem("ms-availablenetworks:"); return; }
        if (busy) return;
        busy = true; UpdateButtons();
        try
        {
            await Task.Run(() => DesktopWifi.Connect(target.Identity.InterfaceGuid, network.Profile));
            lastProfile = network.Profile; Log("已请求连接保存的无线网络。");
            await Task.Delay(2000, lifetime.Token); await RefreshNetworks(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex); }
        finally { busy = false; UpdateButtons(); }
    }

    private async void SettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(settings) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is null) return;
        var updated = dialog.Result;
        try
        {
            if (updated.AutoStart != settings.AutoStart)
            {
                if (!CanModify) throw new UnauthorizedAccessException("修改开机自启动需要管理员权限，请先点击“授予权限”。");
                await new AutoStartManager(runner).SetAsync(updated.AutoStart, Environment.ProcessPath!);
            }
            try { store.Save(updated); }
            catch
            {
                if (updated.AutoStart != settings.AutoStart)
                    await new AutoStartManager(runner).SetAsync(settings.AutoStart, Environment.ProcessPath!);
                throw;
            }
            bool networkChanged = updated.IntervalSeconds != settings.IntervalSeconds || updated.TimeoutSeconds != settings.TimeoutSeconds ||
                updated.AutomaticRecovery != settings.AutomaticRecovery;
            settings = updated; ApplyTheme(); ApplyAppearance();
            if (networkChanged) { workflow.Reset(); settingsRevision++; cycleCancellation?.Cancel(); nextCheck = DateTime.Now.AddSeconds(1); }
            Log("设置已保存。"); UpdateButtons();
            if (networkChanged && settings.AutomaticRecovery && !CanModify && !readOnly) await Authorize();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ApplyTheme()
    {
        ThemeManager.Apply(settings.Theme);
        changingTheme = true;
        ThemeChoice.ItemsSource = DesktopThemes.Choices;
        ThemeChoice.SelectedValue = settings.Theme;
        changingTheme = false;
        foreach (var row in websites) row.RefreshTheme();
    }
    private void ApplyAppearance()
    {
        AppearanceManager.Apply(settings);
        if (appliedScale != settings.UiScalePercent)
            AppearanceManager.SizeWindow(this, 1200, 840, settings.UiScalePercent);
        appliedScale = settings.UiScalePercent;
        System.Windows.Shell.WindowChrome.GetWindowChrome(this).CaptionHeight = 76 * settings.UiScalePercent / 100d;
        double fontScale = settings.FontSize / 13d;
        double scale = settings.UiScalePercent / 100d;
        MinWidth = (1040 + Math.Max(0, settings.FontSize - 13) * 24) * scale;
        MinHeight = (730 + Math.Max(0, settings.FontSize - 13) * 8) * scale;
        if (Width < MinWidth) Width = MinWidth;
        if (Height < MinHeight) Height = MinHeight;
        ThemeChoice.Width = 122 * Math.Max(1, fontScale);
        if (tray?.ContextMenuStrip is { } menu)
        {
            var previous = trayFont; trayFont = new("SimHei", settings.FontSize * .75f);
            menu.Font = trayFont; previous?.Dispose();
        }
    }
    private void ThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingTheme || ThemeChoice.SelectedValue is not string theme || theme == settings.Theme) return;
        try
        {
            var updated = (settings with { Theme = theme }).Validated();
            if (!preview) store.Save(updated);
            settings = updated; ApplyTheme(); Log("已切换为" + DesktopThemes.Choices.Single(t => t.Key == theme).Label + "。");
        }
        catch (Exception ex) { ApplyTheme(); ShowError(ex); }
    }
    internal void PreviewTheme(string theme) { settings = (settings with { Theme = theme }).Validated(); ApplyTheme(); UpdateLayout(); }
    internal void PreviewAppearance(int scale, int font)
    { settings = (settings with { UiScalePercent = scale, FontSize = font }).Validated(); ApplyAppearance(); UpdateLayout(); }

    private async void AuthorizeClick(object sender, RoutedEventArgs e)
    {
        if (readOnly) { Log("此实例以 --read-only 启动，请重新打开程序后授权。"); return; }
        await Authorize();
    }
    private async Task<bool> Authorize()
    {
        if (CanModify) return false;
        Log("正在请求 Windows 管理员授权…");
        bool granted = await Elevation.LaunchAsync(startup ? ["--startup"] : []);
        if (granted) { await ExitAsync(); return true; }
        Log("未获得管理员权限，保留联网检测；Wi-Fi 控制不可用。");
        PermissionBanner.Visibility = Visibility.Visible;
        return false;
    }

    private void SaveSettings()
    { if (!preview) try { store.Save(settings); } catch (Exception ex) { ShowError(ex); } }
    private void SetStatus(string title, string subtitle, bool? online)
    {
        StatusTitle.Text = title; StatusSubtitle.Text = subtitle;
        StatusDot.SetResourceReference(TextBlock.ForegroundProperty, online == false ? "WarningBrush" : online == true ? "AccentBrush" : "MutedBrush");
        if (tray is not null) tray.Text = ("WiFiGuard · " + title)[..Math.Min(63, ("WiFiGuard · " + title).Length)];
    }
    private void UpdateButtons()
    {
        CheckButton.IsEnabled = !busy && !initializing && !exiting;
        MonitorSwitch.IsChecked = monitoring;
        WifiSwitch.IsEnabled = !busy && CanModify && lease?.Acquired == true && target is not null;
        AdapterChoice.IsEnabled = !busy && !scanning; ScanButton.IsEnabled = !busy && !scanning && target is not null;
        if (trayMonitor is not null) trayMonitor.Text = monitoring ? "暂停监测" : "开始监测";
    }
    private void UpdateFooter()
    {
        string state = !monitoring ? "监测已暂停" : busy ? "正在检测 / 恢复" : $"下次检测 {Math.Max(0, (int)(nextCheck - DateTime.Now).TotalSeconds)} 秒后";
        Footer.Text = state + $"  ·  连续断网 {workflow.ConsecutiveOffline}/3 次  ·  " + (settings.AutomaticRecovery ? "自动恢复开启" : "自动恢复关闭") +
            "  ·  " + (CanModify ? "管理员已授权" : "只读检测") + (IsVisible ? "" : "  ·  托盘运行中");
    }
    private void Log(string message)
    {
        activity.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        while (activity.Count > 100) activity.RemoveAt(activity.Count - 1);
    }
    private void ShowError(Exception ex)
    {
        Log(ex.Message);
        if (!preview && !integrationTest && !exiting && IsVisible)
            System.Windows.MessageBox.Show(this, ex.Message, "WiFiGuard", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CreateTray()
    {
        trayIcon = CreateIcon();
        tray = new Forms.NotifyIcon { Icon = trayIcon, Text = "WiFiGuard · 无线守护", Visible = true };
        trayFont = new("SimHei", settings.FontSize * .75f);
        var menu = new Forms.ContextMenuStrip { Font = trayFont };
        menu.Items.Add("打开主窗口", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        trayMonitor = new Forms.ToolStripMenuItem("暂停监测", null, (_, _) => Dispatcher.Invoke(ToggleMonitoring));
        menu.Items.Add(trayMonitor);
        menu.Items.Add("立即检测", null, (_, _) => Dispatcher.Invoke(StartCheck));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("设置", null, (_, _) => Dispatcher.Invoke(() => { ShowFromTray(); SettingsClick(this, new()); }));
        menu.Items.Add("帮助", null, (_, _) => Dispatcher.Invoke(() => { ShowFromTray(); HelpClick(this, new()); }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出软件", null, (_, _) => Dispatcher.Invoke(() => { _ = ExitAsync(); }));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
    }
    private static System.Drawing.Icon CreateIcon()
    {
        using var bitmap = new System.Drawing.Bitmap(32, 32);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(System.Drawing.Color.Transparent);
        using var background = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(32, 55, 39));
        graphics.FillEllipse(background, 0, 0, 32, 32);
        using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(182, 214, 146), 2.7f);
        graphics.DrawArc(pen, 5, 7, 22, 20, 220, 100); graphics.DrawArc(pen, 10, 13, 12, 12, 220, 100);
        using var dot = new System.Drawing.SolidBrush(pen.Color); graphics.FillEllipse(dot, 14, 23, 4, 4);
        nint icon = bitmap.GetHicon();
        try { return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(icon).Clone(); }
        finally { DestroyIcon(icon); }
    }
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    private void Notify(string title, string message)
    { if (!preview && !integrationTest && settings.Notifications && tray is not null) tray.ShowBalloonTip(3000, title, message, Forms.ToolTipIcon.Info); }
    public void ShowFromTray()
    { Show(); WindowState = WindowState.Normal; Activate(); UpdateFooter(); }
    private void HideToTray()
    { Hide(); Notify("无线守护仍在运行", "双击托盘图标打开窗口，右键选择“退出软件”完全退出。"); UpdateFooter(); }
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (preview && !testingTray || exiting) return;
        e.Cancel = true;
        if (settings.RunInBackground) HideToTray(); else _ = ExitAsync();
    }
    private async Task ExitAsync()
    {
        if (exiting) return;
        exiting = true; monitoring = false; timer.Stop(); lifetime.Cancel(); cycleCancellation?.Cancel();
        SetStatus("正在退出", "等待已开始的网卡操作完成…", null);
        try { await Task.WhenAll(currentCycle, currentMutation); } catch (OperationCanceledException) { }
        DisposeResources(); System.Windows.Application.Current.Shutdown();
    }
    public void DisposeResources()
    {
        if (resourcesDisposed) return;
        resourcesDisposed = true; timer.Stop(); lifetime.Cancel();
        if (tray is not null) { tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Dispose(); }
        trayIcon?.Dispose(); trayFont?.Dispose(); lease?.Dispose(); probe.Dispose();
    }
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void LocationClick(object sender, RoutedEventArgs e) => OpenSystem("ms-settings:privacy-location");
    private static void OpenSystem(string uri)
    { try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch (Win32Exception) { } }

    private void HelpClick(object sender, RoutedEventArgs e)
        => CreateHelpWindow().ShowDialog();

    internal Window CreateHelpWindow()
    {
        var help = new Window { Owner = this, Title = "如何使用 · WiFiGuard", WindowStartupLocation = WindowStartupLocation.CenterOwner };
        AppearanceManager.SizeWindow(help, 650, 720, settings.UiScalePercent);
        var body = new StackPanel { Margin = new Thickness(28) };
        void Add(string title, string text)
        {
            var heading = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            heading.SetResourceReference(TextBlock.FontSizeProperty, "Font17"); body.Children.Add(heading);
            body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 0, 22) });
        }
        Add("开始使用", "打开软件后允许管理员授权，选择左侧无线网卡。默认每 60 秒检查一次，点击“立即检测”可马上检查；关闭“自动监测”开关会同时暂停自动恢复。");
        Add("管理 Wi-Fi", "左侧开关控制无线功能。点击“扫描”刷新附近网络；已保存的网络可直接连接，新网络点击“系统连接”后在 Windows 中输入密码。若提示位置权限，按提示打开 Windows 位置设置后重新扫描。");
        Add("自定义检测网站", "在输入框填写域名或完整网址，点击“添加网站”，设置立即保存在本机。至少保留一个网站。任一网站能访问即算联网，所有网站都失败时才恢复 Wi-Fi。");
        Add("断网后会做什么", "第一次断网只打开 Wi-Fi，不重启网卡；连续第二次断网重启网卡并打开 Wi-Fi；连续第三次断网则关闭自动监测，再尝试打开 Wi-Fi，不再重启。任意一个检测网站可达后清零次数，手动重新开启监测也从第一次开始。每轮结束后等待设定间隔。未授权或关闭自动恢复时不修改网络，连续三次仍停止监测。硬件开关或飞行模式需要手动检查。");
        Add("Ping 测试", "输入网站或 IP，点击“测试”，查看 4 次请求的延迟和丢包。目标可能禁止 ICMP，所以 Ping 失败不等于网站不可访问，也不影响自动恢复判断。");
        Add("托盘与退出", "默认关闭主窗口后继续在后台运行。双击 Windows 托盘图标恢复窗口，右键可暂停、检测、打开设置和帮助，或选择“退出软件”。设置中可关闭后台运行。");
        Add("开机自启动与设置", "设置中可调整检测间隔、超时、自动恢复、登录自启动、启动时监测、托盘行为和通知。自启动在当前用户登录后运行，需要管理员授权。移动软件目录后请重新设置自启动。");
        Add("检测范围", "网站检测使用本机当前网络及系统代理。有线或 VPN 能上网时也会判为联网；路由器或宽带断网也会触发恢复，但重启 Wi-Fi 不能修复上游故障。程序不会修改密码或驱动。");
        Add("外观与窗口", "顶部可切换护眼、浅色或深色模式。设置中的“界面与字体”可以调整整体缩放（85%～125%）和黑体字号（12～18），保存后立即生效并在重开时保留。Wi-Fi 和检测网站列表各自纵向滚动，最多展示五项，区域随窗口高度适配。窗口有最小宽度限制，底部不显示横向滚动条。拖动顶部标题栏空白处移动窗口，双击最大化或还原。");
        Add("关于", "WiFiGuard 0.4.1\n设置文件：" + store.FilePath);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.SetResourceReference(FrameworkElement.LayoutTransformProperty, "UiScaleTransform");
        help.Content = scroll;
        return help;
    }

    private void FillPreview()
    {
        activity.Clear();
        initializing = false; monitoring = true;
        AdapterChoice.ItemsSource = new[] { new { Name = "WLAN · Intel AX211" } }; AdapterChoice.SelectedIndex = 0;
        AdapterDetail.Text = "Intel(R) Wi-Fi 6E AX211 160MHz";
        SetSwitch(true); NetworkEmpty.Visibility = Visibility.Collapsed;
        WifiSwitch.IsEnabled = true; ScanButton.IsEnabled = true; CheckButton.IsEnabled = true; AdapterChoice.IsEnabled = true;
        NetworksList.ItemsSource = new WifiNetwork[]
        {
            new("Home_5G", "Home_5G", 96, true, true), new("Studio_WiFi", "", 78, true, false),
            new("Garden", "Garden", 61, true, false), new("Guest_Network", "", 43, false, false)
        };
        foreach (var row in websites) row.Update(new(row.Website, true, row.Host.Contains("baidu") ? 38 : 126, "HTTP 200"));
        SetStatus("互联网连接正常", "2 个检测网站可访问，连接正常。", true);
        LastCheck.Text = "上次检测 16:30:12  ·  2/2 个网站可达";
        Footer.Text = "下次检测 42 秒后  ·  自动恢复开启  ·  关闭窗口后继续托盘运行";
        ScanInfo.Text = "扫描完成 · 4 个可用网络";
        MonitorSwitch.IsChecked = monitoring;
        Log("网络检测正常，2 个网站可达。"); Log("已连接保存的无线网络。"); Log("无线守护已开始监测。");
    }

    public void RunUiSmoke()
    {
        ApplyRadioResult(new(false, false, "已读取实际关闭状态"));
        if (WifiSwitch.IsChecked != false) throw new InvalidOperationException("切换未确认时，界面错误地回滚为打开。");
        ApplyRadioResult(new(false, null, "状态暂未知"));
        if (WifiSwitch.IsChecked is not null) throw new InvalidOperationException("未知无线状态被伪装成打开或关闭。");
        FillPreview(); UpdateLayout();
        foreach (var theme in DesktopThemes.Choices)
        {
            ThemeChoice.IsDropDownOpen = true;
            ThemeChoice.SelectedValue = theme.Key;
            ThemeChoice.IsDropDownOpen = false;
            UpdateLayout();
            if (settings.Theme != theme.Key) throw new InvalidOperationException("主题选择没有应用到设置。");
            var expected = (Color)ColorConverter.ConvertFromString(DesktopThemes.Colors(theme.Key)["CanvasBrush"]);
            if (((SolidColorBrush)Background).Color != expected) throw new InvalidOperationException("主题未更新窗口背景。");
            var monitorLabel = Descendants(MonitorSwitch).OfType<TextBlock>().First(t => t.Text == "自动监测");
            var textColor = (Color)ColorConverter.ConvertFromString(DesktopThemes.Colors(theme.Key)["TextBrush"]);
            if (((SolidColorBrush)monitorLabel.Foreground).Color != textColor) throw new InvalidOperationException("监测开关文字未跟随主题，可能不可读。");
            var label = Descendants(ThemeChoice).OfType<TextBlock>().First(t => t.Text == theme.Label);
            var center = label.TranslatePoint(new Point(label.ActualWidth / 2, label.ActualHeight / 2), ThemeChoice);
            if (Math.Abs(center.X - ThemeChoice.ActualWidth / 2) > 1.5 || Math.Abs(center.Y - ThemeChoice.ActualHeight / 2) > 1.5)
                throw new InvalidOperationException("主题文字没有水平和垂直居中。");
            foreach (var combo in new[] { ThemeChoice, AdapterChoice })
            {
                var toggle = Descendants(combo).OfType<System.Windows.Controls.Primitives.ToggleButton>().First();
                if (toggle.Template.FindName("Chevron", toggle) is not System.Windows.Shapes.Path)
                    throw new InvalidOperationException("下拉箭头未使用统一的矢量样式。");
            }
        }
        PreviewTheme("EyeCare");
        if (NativeHit(new Point(450, 35)) != 2) throw new InvalidOperationException("标题栏空白处没有启用 Windows 拖动命中区。");
        var themeCenter = ThemeChoice.TranslatePoint(new Point(ThemeChoice.ActualWidth / 2, ThemeChoice.ActualHeight / 2), this);
        if (NativeHit(themeCenter) != 1) throw new InvalidOperationException("主题选择器错误地成为拖动区域。");
        int count = websites.Count;
        WebsiteInput.Text = "https://example.com/check"; AddWebsite();
        if (websites.Count != count + 1 || settings.Websites.Length != count + 1) throw new InvalidOperationException("添加网站未更新设置。");
        RemoveWebsite(websites[^1]);
        if (websites.Count != count) throw new InvalidOperationException("删除网站未更新列表。");
        if (!settings.RunInBackground || !settings.AutomaticRecovery) throw new InvalidOperationException("默认后台与恢复设置错误。");
        if (string.IsNullOrEmpty(StatusTitle.Text) || NetworksList.Items.Count != 4) throw new InvalidOperationException("主界面内容未就绪。");
        testingTray = true;
        CreateTray();
        Close();
        if (IsVisible || tray?.Visible != true) throw new InvalidOperationException("关闭窗口未保留托盘。");
        ShowFromTray();
        if (!IsVisible) throw new InvalidOperationException("托盘恢复窗口失败。");
        bool before = monitoring;
        MonitorSwitch.IsChecked = !before;
        MonitorSwitch.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (monitoring == before || MonitorSwitch.IsChecked != monitoring) throw new InvalidOperationException("监测开关未生效。");
        MonitorSwitch.IsChecked = before;
        MonitorSwitch.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        trayMonitor!.PerformClick();
        if (monitoring == before || MonitorSwitch.IsChecked != monitoring) throw new InvalidOperationException("托盘菜单未同步监测开关。");
        trayMonitor.PerformClick();
        workflow.Observe(false); workflow.Observe(false); workflow.Observe(false); StopAfterOfflineLimit();
        if (monitoring || MonitorSwitch.IsChecked != false || trayMonitor.Text != "开始监测")
            throw new InvalidOperationException("三次断网后监测开关和托盘未停止。");
        SetMonitoring(true);
        if (workflow.ConsecutiveOffline != 0) throw new InvalidOperationException("重新开启监测未清零次数。");
        foreach (var (scale, font) in new[] { (85, 12), (115, 16), (125, 18) })
        {
            PreviewAppearance(scale, font);
            if (Math.Abs(FontSize - font) > .01 || FontFamily.Source != "SimHei") throw new InvalidOperationException("黑体字号未应用。");
            if (Math.Abs(((ScaleTransform)((FrameworkElement)Content).LayoutTransform).ScaleX - scale / 100d) > .01)
                throw new InvalidOperationException("界面缩放未应用。");
            if (NativeHit(new Point(450 * scale / 100d, 35 * scale / 100d)) != 2)
                throw new InvalidOperationException("缩放后标题栏无法拖动。");
            CheckScrollbars(MainBody);
        }
        PreviewAppearance(100, 13);
        CheckListLayout();
        testingTray = false;
        FillPreview();
    }

    internal void PreviewOverflow(bool enabled)
    {
        if (enabled)
        {
            NetworksList.ItemsSource = Enumerable.Range(1, 12).Select(i =>
                new WifiNetwork($"Network_{i:00}", "saved-profile", (uint)(100 - i * 4), true, i == 1)).ToArray();
            websites.Clear();
            for (int i = 1; i <= 12; i++)
            {
                var row = new WebsiteRow($"https://site{i:00}.example/");
                row.Update(new(row.Website, true, 25 + i * 3, "HTTP 200")); websites.Add(row);
            }
            WebsiteCount.Text = "12 个检测网站"; ScanInfo.Text = "扫描完成 · 12 个可用网络";
        }
        else { ReplaceWebsites(); FillPreview(); }
        UpdateLayout();
        foreach (var list in new[] { NetworksList, WebsitesList })
            Descendants(list).OfType<ScrollViewer>().First().ScrollToHome();
        UpdateLayout();
    }

    private void CheckListLayout()
    {
        try
        {
            PreviewOverflow(true);
            foreach (var (percent, font) in new[] { (85, 12), (100, 13), (115, 16), (125, 18) })
            {
                PreviewAppearance(percent, font);
                double scale = percent / 100d;
                Height = 1400 * scale; UpdateLayout();
                foreach (var list in new[] { NetworksList, WebsitesList })
                {
                    var scroll = Descendants(list).OfType<ScrollViewer>().First();
                    scroll.ScrollToHome(); UpdateLayout();
                    if (scroll.ScrollableHeight <= 0 || scroll.ComputedVerticalScrollBarVisibility != Visibility.Visible)
                        throw new InvalidOperationException("长列表没有在自己的区域内显示纵向滚动条。");
                    int visible = 0;
                    var viewport = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
                    for (int i = 0; i < list.Items.Count; i++)
                    {
                        if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement item) continue;
                        var top = item.TranslatePoint(new Point(), viewport).Y;
                        if (Math.Min(top + item.ActualHeight, viewport.ActualHeight) - Math.Max(top, 0) > 1) visible++;
                    }
                    if (visible is < 1 or > 5) throw new InvalidOperationException($"列表显示 {visible} 项，超出一至五项的范围。");
                    scroll.ScrollToEnd(); UpdateLayout();
                    if (scroll.VerticalOffset < scroll.ScrollableHeight - 1)
                        throw new InvalidOperationException("无法通过列表自己的滚动条查看最后一项。");
                }
                double tallHeight = NetworksList.ActualHeight, tallWebsiteHeight = WebsitesList.ActualHeight;
                Height = MinHeight; Width = MinWidth - 200 * scale; UpdateLayout();
                if (ActualWidth < MinWidth - 1) throw new InvalidOperationException("窗口宽度未受最小值限制。");
                if (NetworksList.ActualHeight > WifiListArea.ActualHeight + 1 || NetworksList.ActualHeight >= tallHeight - 1)
                    throw new InvalidOperationException("Wi-Fi 列表没有随窗口高度缩小。");
                if (WebsitesList.ActualHeight <= 0 || WebsitesList.ActualHeight >= tallWebsiteHeight - 1)
                    throw new InvalidOperationException("检测网站列表没有随窗口高度缩小。");
                var bounds = MainBody.TransformToAncestor(this).TransformBounds(new Rect(MainBody.RenderSize));
                if (bounds.Right > ActualWidth + 1 || Descendants(MainBody).OfType<ScrollViewer>()
                    .Any(s => s.ComputedHorizontalScrollBarVisibility == Visibility.Visible))
                    throw new InvalidOperationException("最小宽度下内容溢出或出现横向滚动条。");
                CheckScrollbars(MainBody);
            }
        }
        finally { PreviewAppearance(100, 13); Width = 1200; Height = 840; PreviewOverflow(false); }
    }

    internal static void CheckScrollbars(DependencyObject root)
    {
        foreach (var bar in Descendants(root).OfType<System.Windows.Controls.Primitives.ScrollBar>())
        {
            bar.ApplyTemplate();
            if (bar.Template.FindName("PART_Track", bar) is not System.Windows.Controls.Primitives.Track track || track.Thumb is null)
                throw new InvalidOperationException("滚动条缺少可拖动的滑块。");
            var expected = ((SolidColorBrush)ThemeManager.Brush("ScrollThumbBrush")).Color;
            if (((SolidColorBrush)track.Thumb.Background).Color != expected)
                throw new InvalidOperationException("滚动条未适配主题颜色。");
        }
    }

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private int NativeHit(Point point)
    {
        var screen = PointToScreen(point);
        int coordinates = ((int)screen.Y << 16) | ((int)screen.X & 0xffff);
        return (int)SendMessage(new WindowInteropHelper(this).Handle, 0x0084, 0, (nint)coordinates);
    }
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    internal async Task RunLiveSmokeAsync(string output)
    {
        await initialized.Task.WaitAsync(TimeSpan.FromSeconds(35));
        timer.Stop(); monitoring = false;
        cycleCancellation?.Cancel(); await currentCycle;
        await CheckAsync();
        if (WifiSwitch.IsEnabled || PermissionBanner.Visibility != Visibility.Visible)
            throw new InvalidOperationException("只读主窗口错误地允许修改网卡。");
        Close();
        if (IsVisible || tray?.Visible != true) throw new InvalidOperationException("真实主窗口未收起到托盘。");
        ShowFromTray();
        if (!IsVisible || websites.Count == 0) throw new InvalidOperationException("真实主窗口恢复或网站列表失败。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            result = "passed", networkMutations = 0, readOnly = true,
            nativeScanRequested = true, scanStatus = ScanInfo.Text, websiteRows = websites.Count, status = StatusTitle.Text,
            closeToTray = true, restoredFromTray = true, modificationControlsDisabled = true
        }));
    }
}
