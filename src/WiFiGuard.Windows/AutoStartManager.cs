using System.Security.Principal;
using System.Xml.Linq;

namespace WiFiGuard.Windows;

public sealed class AutoStartManager(PowerShellRunner runner)
{
    private static string UserSid => WindowsIdentity.GetCurrent().User!.Value;
    internal const string SetScript = """
        $r = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $folder = $scheduler.GetFolder('\')
        if ($r.Enabled) {
            $null = $folder.RegisterTask([string]$r.Name, [string]$r.Xml, 6, $null, $null, 3, $null)
        } else {
            try { $null = $folder.GetTask([string]$r.Name) } catch { 'OK'; exit 0 }
            $folder.DeleteTask([string]$r.Name, 0)
        }
        'OK'
        """;
    public async Task SetAsync(bool enabled, string executable)
    {
        string sid = UserSid;
        var result = await runner.RunAsync(SetScript,
            new { Enabled = enabled, Name = "WiFiGuard-" + sid, Xml = enabled ? BuildTaskXml(executable, sid) : "" },
            15, CancellationToken.None);
        if (result.TimedOut || result.ExitCode != 0 || result.Output.Trim() != "OK")
            throw new IOException("开机自启动设置失败，请确认管理员授权后重试。");
    }

    public async Task<bool> IsEnabledAsync()
    {
        const string script = """
            $r = [Console]::In.ReadToEnd() | ConvertFrom-Json
            $scheduler = New-Object -ComObject 'Schedule.Service'
            $scheduler.Connect()
            try { $task = $scheduler.GetFolder('\').GetTask([string]$r.Name); [string][bool]$task.Enabled }
            catch { 'False' }
            """;
        var result = await runner.RunAsync(script, new { Name = "WiFiGuard-" + UserSid }, 10, default);
        if (result.TimedOut || result.ExitCode != 0 || !bool.TryParse(result.Output.Trim(), out bool enabled))
            throw new IOException("无法确认开机自启动状态。");
        return enabled;
    }

    public static string BuildTaskXml(string executable, string sid)
    {
        if (!Path.IsPathFullyQualified(executable) || !sid.StartsWith("S-1-", StringComparison.Ordinal))
            throw new ArgumentException("自启动路径或用户标识无效。");
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement E(string name, object? content) => new(ns + name, content);
        return new XDocument(new XDeclaration("1.0", "utf-16", null),
            new XElement(ns + "Task", new XAttribute("version", "1.3"),
                E("RegistrationInfo", E("Description", "WiFiGuard 登录后启动无线守护")),
                E("Triggers", new XElement(ns + "LogonTrigger", E("Enabled", "true"), E("UserId", sid))),
                E("Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    E("UserId", sid), E("LogonType", "InteractiveToken"), E("RunLevel", "HighestAvailable"))),
                E("Settings", new object[]
                {
                    E("MultipleInstancesPolicy", "IgnoreNew"), E("DisallowStartIfOnBatteries", "false"),
                    E("StopIfGoingOnBatteries", "false"), E("StartWhenAvailable", "true"),
                    E("ExecutionTimeLimit", "PT0S"), E("Enabled", "true")
                }),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    E("Exec", new object[] { E("Command", executable), E("Arguments", "--startup"),
                        E("WorkingDirectory", Path.GetDirectoryName(executable)) })))).ToString();
    }
}
