using WiFiGuard.Core;
using WiFiGuard.Windows;

namespace WiFiGuard.Cli;

public static class SimpleConsoleHost
{
    public static async Task<int> RunAsync(SimpleArguments args)
    {
        var runner = new PowerShellRunner();
        var catalog = new AdapterCatalog(runner);
        var catalogResult = await catalog.ReadAsync(null, default);
        var available = catalogResult.Adapters;
        Adapter target;
        if (args.Adapter is Guid id)
            target = available.SingleOrDefault(a => a.Identity.InterfaceGuid == id)
                ?? throw new InvalidDataException("找不到指定无线网卡。");
        else if (available.Count == 1) target = available[0];
        else if (available.Count == 0) throw new InvalidDataException("没有找到无线网卡。");
        else
        {
            Console.WriteLine("请选择要重启的无线网卡：");
            for (int i = 0; i < available.Count; i++)
                Console.WriteLine($"{i + 1}. {Clean(available[i].Name)} — {Clean(available[i].Description)}");
            if (Console.IsInputRedirected || !int.TryParse(Console.ReadLine(), out int index) || index < 1 || index > available.Count)
                throw new ArgumentException("未选择有效的无线网卡。也可使用 --adapter 指定 GUID。");
            target = available[index - 1];
        }

        Console.WriteLine($"WiFiGuard 简版 | {Clean(target.Name)} | 每 {args.IntervalSeconds} 秒检测一次");
        if (!args.CheckOnly && !target.Enabled)
            throw new InvalidDataException("无线网卡已被禁用，请先启用后再运行程序。");
        if (!args.CheckOnly && !Elevation.IsAdministrator)
        {
            Console.WriteLine("请在 Windows 授权窗口中选择“是”，以允许自动重启 Wi-Fi。");
            if (await Elevation.LaunchAsync(args.ElevatedArguments(target.Identity.InterfaceGuid))) return 0;
            Console.WriteLine("未获得授权或程序未能启动，自动恢复未运行。");
            return 2;
        }

        using var lease = args.CheckOnly ? null : new MachineLease(target.Identity.InterfaceGuid);
        if (lease is not null && !lease.Acquired)
            throw new InvalidDataException("这块无线网卡已有一个程序实例在运行，请勿重复启动。");
        using var controls = new SimpleControls();
        using var internet = new SimpleInternetCheck();
        var executor = new RecoveryExecutor(runner, new GuardOptions
        {
            AdapterGuid = target.Identity.InterfaceGuid, DeviceId = target.Identity.PnpDeviceId
        });
        async Task<SimpleRestartResult> Restart(CancellationToken cancellationToken)
        {
            var current = await catalog.ReadAsync(null, cancellationToken);
            var matches = current.Adapters.Where(a => a.Identity.InterfaceGuid == target.Identity.InterfaceGuid).ToArray();
            if (matches.Length != 1 || !RecoveryCoordinator.SameTarget(matches[0].Identity, target.Identity))
                return new(false, "无线网卡发生变化，已停止。请重新启动程序选择网卡。");
            if (!matches[0].Enabled)
                return new(false, "无线网卡已被禁用，已停止自动恢复。");
            cancellationToken.ThrowIfCancellationRequested();
            // Once started, let the bounded device operation finish even if the user requests exit.
            var result = await executor.RestartAsync(target.Identity, Guid.NewGuid(), CancellationToken.None);
            return result.Success && !result.StateUnknown
                ? new(true, $"Wi-Fi 已重启，{args.IntervalSeconds} 秒后再次检查互联网。")
                : new(false, "Wi-Fi 重启失败或结果未确认，已停止。请在设备管理器检查无线网卡是否启用。");
        }
        void Report(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
        var watchdog = new SimpleWatchdog(internet, Restart, new SystemClock(), Report, args.IntervalSeconds);
        Elevation.SignalReady(args.Handoff);
        try
        {
            if (args.CheckOnly)
            {
                Console.WriteLine("本次仅检查一次，不重启 Wi-Fi，不申请管理员授权。");
                var result = await watchdog.CheckOnceAsync(false, controls.Token);
                return result.Online ? 0 : 3;
            }
            Console.WriteLine("联网失败就重启 Wi-Fi。按 Q 或 Ctrl+C 退出。");
            if (!await watchdog.RunAsync(controls.Token)) return 2;
        }
        catch (OperationCanceledException) when (controls.Token.IsCancellationRequested) { }
        Console.WriteLine("程序已停止。");
        return 0;
    }

    private static string Clean(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());

    private sealed class SimpleControls : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private readonly ConsoleCancelEventHandler cancelHandler;
        private readonly Task input;
        public CancellationToken Token => cancellation.Token;
        public SimpleControls()
        {
            cancelHandler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancelHandler;
            input = Console.IsInputRedirected ? Task.CompletedTask : Task.Run(async () =>
            {
                try
                {
                    while (!Token.IsCancellationRequested)
                    {
                        if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Q)
                        { cancellation.Cancel(); return; }
                        await Task.Delay(100, Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { }
            });
        }
        public void Dispose()
        {
            cancellation.Cancel();
            Console.CancelKeyPress -= cancelHandler;
            input.GetAwaiter().GetResult();
            cancellation.Dispose();
        }
    }
}
