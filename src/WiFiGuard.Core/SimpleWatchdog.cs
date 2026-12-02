namespace WiFiGuard.Core;

public interface IInternetCheck
{
    Task<bool> IsOnlineAsync(CancellationToken cancellationToken);
}

public sealed record SimpleRestartResult(bool Success, string Message);
public sealed record SimpleCycleResult(bool Online, bool Restarted, bool Stop);

/// <summary>One internet check, at most one restart, then a full wait before the next cycle.</summary>
public sealed class SimpleWatchdog(
    IInternetCheck internet,
    Func<CancellationToken, Task<SimpleRestartResult>> restart,
    IClock clock,
    Action<string> report,
    int intervalSeconds = 60)
{
    public async Task<SimpleCycleResult> CheckOnceAsync(bool allowRestart, CancellationToken cancellationToken)
    {
        bool online = await internet.IsOnlineAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (online)
        {
            report("网络正常。");
            return new(true, false, false);
        }
        if (!allowRestart)
        {
            report("无法连接互联网。本次仅检查，不重启 Wi-Fi。");
            return new(false, false, false);
        }

        report("无法连接互联网，正在重启 Wi-Fi……");
        var result = await restart(cancellationToken);
        report(result.Message);
        return new(false, result.Success, !result.Success);
    }

    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        if (intervalSeconds is < 10 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await CheckOnceAsync(true, cancellationToken);
            if (result.Stop) return false;
            await clock.Delay(TimeSpan.FromSeconds(intervalSeconds), cancellationToken);
        }
        return true;
    }
}
