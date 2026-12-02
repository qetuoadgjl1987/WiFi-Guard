using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Security.Principal;
using WiFiGuard.Windows;

namespace WiFiGuard.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? showRegistration;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool render = e.Args.Contains("--render");
        bool smoke = e.Args.Contains("--ui-smoke");
        bool readOnly = e.Args.Contains("--read-only");
        if (e.Args.Contains("--live-smoke"))
        {
            string output = Argument(e.Args, "--output") ?? Path.Combine(Environment.CurrentDirectory, "artifacts", "desktop-live-smoke.json");
            var live = new MainWindow(readOnly: true, integrationTest: true)
                { Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
            MainWindow = live;
            try { live.Show(); await live.RunLiveSmokeAsync(output); live.DisposeResources(); Shutdown(0); }
            catch (Exception ex)
            {
                live.DisposeResources(); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new { result = "failed", error = ex.Message })); Shutdown(2);
            }
            return;
        }
        if (e.Args.Contains("--diagnostics"))
        {
            string output = Argument(e.Args, "--output") ?? Path.Combine(Environment.CurrentDirectory, "artifacts", "desktop-diagnostics.json");
            try { await DesktopDiagnostics.RunAsync(output); Shutdown(0); }
            catch (Exception ex)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new { result = "failed", error = ex.Message }));
                Shutdown(2);
            }
            return;
        }
        if (render || smoke)
        {
            try
            {
                string output = Argument(e.Args, "--output") ?? Path.Combine(Environment.CurrentDirectory, "artifacts", "desktop-preview.png");
                var window = new MainWindow(true, true);
                MainWindow = window;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -10000; window.Top = -10000; window.ShowInTaskbar = false;
                window.Show(); window.UpdateLayout();
                if (smoke) window.RunUiSmoke();
                window.PreviewTheme(Argument(e.Args, "--theme") ?? "EyeCare");
                Render(window, output);
                foreach (string theme in new[] { "Light", "Dark" })
                {
                    window.PreviewTheme(theme);
                    Render(window, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "desktop-" + theme.ToLowerInvariant() + ".png"));
                }
                window.PreviewTheme("EyeCare");
                window.PreviewOverflow(true);
                Render(window, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "desktop-lists.png"));
                window.Width = window.MinWidth;
                Render(window, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "desktop-min-width.png"));
                window.Width = 1200;
                window.PreviewOverflow(false);
                window.PreviewAppearance(125, 18);
                Render(window, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "desktop-large.png"));
                var largeSettings = new SettingsWindow(new() { UiScalePercent = 125, FontSize = 18 }) { Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
                largeSettings.Show(); largeSettings.UpdateLayout();
                if (smoke) largeSettings.CheckScrolling();
                Render(largeSettings, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "settings-large.png"));
                largeSettings.Close();
                window.PreviewAppearance(100, 13);
                var settings = new SettingsWindow(new WiFiGuard.Core.DesktopSettings()) { Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
                settings.Show(); settings.UpdateLayout();
                foreach (var theme in WiFiGuard.Core.DesktopThemes.Choices)
                {
                    window.PreviewTheme(theme.Key);
                    if (smoke) { settings.CheckThemeCaption(); settings.CheckScrolling(); }
                    Render(settings, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "settings-" + theme.Key.ToLowerInvariant() + ".png"));
                }
                window.PreviewTheme("EyeCare");
                Render(settings, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "settings-preview.png"));
                settings.Close();
                if (smoke)
                {
                    var edit = new SettingsWindow(new()) { Left = -10000, Top = -10000, WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
                    edit.Loaded += (_, _) => edit.Dispatcher.BeginInvoke(edit.SmokeSave);
                    if (edit.ShowDialog() != true || edit.Result?.IntervalSeconds != 120 || edit.Result.TimeoutSeconds != 7 || edit.Result.RunInBackground || edit.Result.Theme != "Dark" || edit.Result.UiScalePercent != 115 || edit.Result.FontSize != 16)
                        throw new InvalidOperationException("设置对话框没有保存用户输入。");
                }
                var help = window.CreateHelpWindow();
                help.Left = -10000; help.Top = -10000; help.WindowStartupLocation = WindowStartupLocation.Manual; help.ShowInTaskbar = false;
                help.Show(); help.UpdateLayout();
                Render(help, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "help-preview.png"));
                help.Close(); window.DisposeResources();
                File.WriteAllText(output + ".result.json", "{\"result\":\"passed\",\"mode\":\"preview-only\",\"networkMutations\":0}");
                Shutdown(0);
            }
            catch (Exception ex)
            { File.WriteAllText(Path.Combine(Path.GetTempPath(), "WiFiGuard-ui-error.txt"), ex.ToString()); Shutdown(2); }
            return;
        }
        try
        {
            string sid = WindowsIdentity.GetCurrent().User!.Value;
            string name = @"Local\WiFiGuard.Desktop." + sid;
            if (!Elevation.IsAdministrator && !readOnly && Argument(e.Args, "--handoff") is null)
            {
                try { using var active = EventWaitHandle.OpenExisting(name + ".True.Show"); active.Set(); Shutdown(); return; }
                catch (WaitHandleCannotBeOpenedException) { }
                catch (UnauthorizedAccessException) { }
            }
            name += "." + Elevation.IsAdministrator;
            instance = new Mutex(false, name);
            bool acquired;
            try { acquired = instance.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                using var request = EventWaitHandle.OpenExisting(name + ".Show");
                request.Set(); Elevation.SignalReady(Argument(e.Args, "--handoff")); Shutdown(); return;
            }
            showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
            var main = new MainWindow(false, readOnly, e.Args.Contains("--startup"), Argument(e.Args, "--handoff"));
            MainWindow = main;
            showRegistration = ThreadPool.RegisterWaitForSingleObject(showRequest,
                (_, _) => Dispatcher.BeginInvoke(main.ShowFromTray), null, Timeout.Infinite, false);
            main.Show();
        }
        catch (Exception ex)
        { System.Windows.MessageBox.Show("程序无法启动：" + ex.Message, "WiFiGuard"); Shutdown(2); }
    }

    private static string? Argument(string[] args, string key)
    { int i = Array.IndexOf(args, key); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

    private static void Render(Window window, string output)
    {
        window.Measure(new System.Windows.Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        var bounds = root.TransformToAncestor(window).TransformBounds(new Rect(root.RenderSize));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var file = File.Create(output); encoder.Save(file);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        showRegistration?.Unregister(null); showRequest?.Dispose();
        if (instance is not null)
        {
            try { instance.ReleaseMutex(); } catch (ApplicationException) { }
            instance.Dispose();
        }
        base.OnExit(e);
    }
}
