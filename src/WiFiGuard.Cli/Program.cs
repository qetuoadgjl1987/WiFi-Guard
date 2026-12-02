using System.Text;
using System.Text.Json;
using WiFiGuard.Cli;
using WiFiGuard.Core;
using WiFiGuard.Windows;

Console.OutputEncoding=new UTF8Encoding(false);
try
{
    if (args is ["--help"] or ["-h"])
    {
        Console.WriteLine("""
            WiFiGuard 0.2.0 简版

            双击 wifi-guard.exe，允许管理员授权后开始运行。
            每 60 秒检查互联网；联网失败就重启 Wi-Fi，然后等待下一轮。
            按 Q 或 Ctrl+C 停止。

            wifi-guard.exe --interval 120    改为每 120 秒检查
            wifi-guard.exe --check           只检查一次，不重启、不申请授权
            """);
        return 0;
    }
    if (SimpleArguments.Handles(args))
    {
        var simple = SimpleArguments.Parse(args);
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("仅支持 Windows 11 x64。"); return 1; }
        return await SimpleConsoleHost.RunAsync(simple);
    }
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
    if (argsParsed.Command=="version") { Console.WriteLine("0.2.0"); return 0; }
    if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("仅支持 Windows 11 x64。"); return 1; }
    return await ConsoleHost.RunAsync(argsParsed);
}
catch (Exception e) when (e is ArgumentException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"运行失败 ({e.GetType().Name})：{SafeError(e)}");
    return 2;
}

static string SafeError(Exception e)=>e is ArgumentException or InvalidDataException ? e.Message :
    "设备查询或文件访问失败，程序已停止。请检查无线网卡和运行权限。";
