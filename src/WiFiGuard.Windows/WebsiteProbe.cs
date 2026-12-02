using System.Diagnostics;
using System.Net.NetworkInformation;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed class WebsiteProbe : IWebsiteProbe, IDisposable
{
    private readonly HttpClient client;
    public WebsiteProbe() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = true,
        MaxResponseDrainSize = 0, ResponseDrainTimeout = TimeSpan.Zero,
        MaxResponseHeadersLength = 16, PooledConnectionLifetime = TimeSpan.FromSeconds(30)
    }) { }
    internal WebsiteProbe(HttpMessageHandler handler)
    {
        client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WiFiGuard/0.3");
    }
    public async Task<WebsiteCheck> CheckAsync(string website, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, website);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return new(website, true, elapsed.ElapsedMilliseconds, $"HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(website, false, elapsed.ElapsedMilliseconds, "连接超时"); }
        catch (HttpRequestException ex)
        {
            string detail = ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "域名解析失败",
                HttpRequestError.SecureConnectionError => "TLS 连接失败",
                _ => "连接失败"
            };
            return new(website, false, elapsed.ElapsedMilliseconds, detail);
        }
        catch (IOException) { return new(website, false, elapsed.ElapsedMilliseconds, "网络读取失败"); }
    }
    public void Dispose() => client.Dispose();
}

public sealed record PingReading(bool Success, long Milliseconds, string Message);
public static class DesktopPing
{
    public static async Task<IReadOnlyList<PingReading>> RunAsync(string input, CancellationToken cancellationToken)
    {
        string host = DesktopSettings.PingHost(input);
        var results = new List<PingReading>();
        for (int i = 0; i < 4; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(2), new byte[32], cancellationToken: cancellationToken);
                results.Add(new(reply.Status == IPStatus.Success, reply.RoundtripTime,
                    reply.Status == IPStatus.Success ? $"回复：{reply.RoundtripTime} ms" : $"未响应：{reply.Status}"));
            }
            catch (PingException) { results.Add(new(false, 0, "主机未响应或无法解析")); }
            if (i < 3) await Task.Delay(250, cancellationToken);
        }
        return results;
    }
}
