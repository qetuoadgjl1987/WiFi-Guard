using System.Net;
using WiFiGuard.Windows;
using Xunit;

namespace WiFiGuard.Tests;

public class SimpleInternetCheckTests
{
    private static readonly Uri[] Targets = [new("https://first.example/"), new("https://second.example/")];
    private sealed class Handler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(++Calls, cancellationToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ReachablePublicHttpsHostShortCircuitsSecondRequest(HttpStatusCode code)
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(code)));
        using var probe = new SimpleInternetCheck(handler, Targets, TimeSpan.FromSeconds(1));
        Assert.True(await probe.IsOnlineAsync(default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact] public async Task FirstHostFailureFallsBackToSecondHost()
    {
        var handler = new Handler((n, _) => n == 1 ? throw new HttpRequestException("offline") :
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var probe = new SimpleInternetCheck(handler, Targets, TimeSpan.FromSeconds(1));
        Assert.True(await probe.IsOnlineAsync(default));
        Assert.Equal(2, handler.Calls);
    }

    [Fact] public async Task BothUnsuccessfulHostsMeanOffline()
    {
        var handler = new Handler((_, _) => throw new HttpRequestException("Cannot reach either host"));
        using var probe = new SimpleInternetCheck(handler, Targets, TimeSpan.FromSeconds(1));
        Assert.False(await probe.IsOnlineAsync(default));
        Assert.Equal(2, handler.Calls);
    }

    [Fact] public async Task TimeoutFallsBackWithoutBeingTreatedAsUserCancellation()
    {
        var handler = new Handler(async (n, ct) =>
        {
            if (n == 1) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var probe = new SimpleInternetCheck(handler, Targets, TimeSpan.FromMilliseconds(50));
        Assert.True(await probe.IsOnlineAsync(default));
        Assert.Equal(2, handler.Calls);
    }

    [Fact] public async Task UserCancellationDoesNotBecomeAnOfflineResult()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(async (_, ct) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var probe = new SimpleInternetCheck(handler, Targets, TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.IsOnlineAsync(cancellation.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact] public void HandlerUsesSystemProxyButRetainsNormalTlsValidation()
    {
        using var handler = SimpleInternetCheck.CreateHandler();
        Assert.True(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(0, handler.MaxResponseDrainSize);
    }
}
