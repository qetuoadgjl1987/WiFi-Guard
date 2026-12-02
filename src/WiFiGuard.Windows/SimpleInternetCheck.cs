using WiFiGuard.Core;

namespace WiFiGuard.Windows;

/// <summary>Checks the computer's current internet connection, including its system proxy/routes.</summary>
public sealed class SimpleInternetCheck : IInternetCheck, IDisposable
{
    private static readonly Uri[] DefaultTargets =
        [new("https://www.baidu.com/"), new("https://www.microsoft.com/")];
    private readonly HttpClient client;
    private readonly IReadOnlyList<Uri> targets;
    private readonly TimeSpan timeout;

    public SimpleInternetCheck() : this(CreateHandler(), DefaultTargets, TimeSpan.FromSeconds(5)) { }

    internal SimpleInternetCheck(HttpMessageHandler handler, IReadOnlyList<Uri> targets, TimeSpan timeout)
    {
        if (targets.Count != 2 || targets.Any(u => !u.IsAbsoluteUri || u.Scheme != "https"))
            throw new ArgumentException("需要两个 HTTPS 检测地址。", nameof(targets));
        this.targets = targets;
        this.timeout = timeout;
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WiFiGuard/0.2");
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = true,
        UseCookies = false,
        MaxResponseDrainSize = 0,
        ResponseDrainTimeout = TimeSpan.Zero,
        MaxResponseHeadersLength = 16,
        PooledConnectionLifetime = TimeSpan.FromSeconds(30)
    };

    public async Task<bool> IsOnlineAsync(CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(timeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                // HTTPS proves that the configured public host answered. Redirects are not followed.
                // Even a site's 403/500 proves internet reachability; rebooting Wi-Fi cannot fix that site.
                if ((int)response.StatusCode is >= 200 and <= 599) return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (IOException) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    public void Dispose() => client.Dispose();
}
