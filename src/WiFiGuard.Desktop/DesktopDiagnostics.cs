using System.Text.Json;
using WiFiGuard.Core;
using WiFiGuard.Windows;

namespace WiFiGuard.Desktop;

internal static class DesktopDiagnostics
{
    // Read-only diagnostics: never register tasks, set radios, connect profiles, or restart adapters.
    public static async Task RunAsync(string output)
    {
        var runner = new PowerShellRunner();
        var catalog = await new AdapterCatalog(runner).ReadAsync(null, default);
        var adapter = catalog.Adapters.FirstOrDefault() ?? throw new IOException("未枚举到无线网卡。");
        var panel = await DesktopWifi.ReadAsync(adapter.Identity.InterfaceGuid, false, default);
        using var probe = new WebsiteProbe();
        var checks = await Task.WhenAll(new DesktopSettings().Websites.Select(w => probe.CheckAsync(w, 5, default)));
        var ping = await DesktopPing.RunAsync("www.baidu.com", default);
        const string validate = """
            $r = [Console]::In.ReadToEnd() | ConvertFrom-Json
            $scheduler = New-Object -ComObject 'Schedule.Service'
            $scheduler.Connect()
            $definition = $scheduler.NewTask(0)
            $definition.XmlText = [string]$r.Xml
            if ($definition.Actions.Count -ne 1) { throw 'Unexpected task action count' }
            $tokens = $null; $errors = $null
            $null = [Management.Automation.Language.Parser]::ParseInput([string]$r.Script, [ref]$tokens, [ref]$errors)
            if ($errors.Count) { throw 'Action script syntax invalid' }
            'OK'
            """;
        string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var validation = await runner.RunAsync(validate, new
        {
            Xml = AutoStartManager.BuildTaskXml(Environment.ProcessPath!, sid), Script = DesktopWifiDevice.ActionScript
        }, 15, default);
        if (validation.ExitCode != 0 || validation.Output.Trim() != "OK") throw new IOException("自启动 XML 或 Wi-Fi 操作脚本验证失败。");
        string path = Path.GetFullPath(output); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            result = "passed", version = "0.3.0", readOnly = true, networkMutations = 0,
            wirelessAdapters = catalog.Adapters.Count, adapterEnabled = adapter.Enabled,
            radioOn = panel.RadioOn, hardwareOff = panel.HardwareOff, networkCount = panel.Networks.Count,
            locationPermissionRequired = panel.Message.Contains("位置权限"),
            websites = checks.Select(c => new { c.Website, c.Reachable, c.ElapsedMilliseconds, c.Detail }),
            ping = new { sent = ping.Count, replies = ping.Count(p => p.Success) },
            startupXmlValidatedWithoutRegistration = true, actionScriptSyntaxValidatedWithoutExecution = true
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
