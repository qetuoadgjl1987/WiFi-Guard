using System.Text;
using System.Text.Json;
using WiFiGuard.Cli;
using WiFiGuard.Core;
using WiFiGuard.Windows;

Console.OutputEncoding=new UTF8Encoding(false);
try
{
    var argsParsed=CliArguments.Parse(args);
    if (argsParsed.Command=="help")
    {
        Console.WriteLine("""
            WiFiGuard 0.1.0 — Windows Wi-Fi 检测与授权恢复（开发验证版）

            wifi-guard adapters [--json]
            wifi-guard watch --adapter <InterfaceGuid> [--config <file>]
            wifi-guard watch --config <file>
            wifi-guard watch --adapter <InterfaceGuid> --auto-recover
            wifi-guard watch --adapter <InterfaceGuid> --recover-once

            默认观察模式，不修改网络。--auto-recover 与 --recover-once 互斥，需 UAC 授权。
            P 暂停/继续；R 手动恢复；A 显式开启/重新开启自动恢复；Q / Ctrl+C 退出。
            --samples <N> 只读采集 N 轮后退出；--no-probe 禁用通信探测；--no-scan 禁用诊断扫描。
            --json 输出隐私过滤后的 JSON Lines。详见 README.md 与 docs/实施验证记录.md。
            """);
        return 0;
    }
    if (argsParsed.Command=="version") { Console.WriteLine("0.1.0"); return 0; }
    if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("仅支持 Windows 11 x64。"); return 1; }
    return await ConsoleHost.RunAsync(argsParsed);
}
catch (Exception e) when (e is ArgumentException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"启动失败 ({e.GetType().Name})：{SafeError(e)}");
    return 2;
}

static string SafeError(Exception e)=>e is ArgumentException or InvalidDataException ? e.Message :
    "配置、设备查询或文件访问失败，请检查参数、配置文件与权限。未执行恢复。";
