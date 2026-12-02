using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using WiFiGuard.Core;
using WiFiGuard.Windows;
using Xunit;

namespace WiFiGuard.Tests;

public class ProbeTests
{
    [Fact] public void I07_ProbeNeverFollowsRedirectsOrDrainsResponseBodies()
    {
        using var handler=ConnectivityProbe.CreateHandler();
        Assert.False(handler.AllowAutoRedirect); Assert.False(handler.UseProxy);
        Assert.Equal(0,handler.MaxResponseDrainSize); Assert.Equal(TimeSpan.Zero,handler.ResponseDrainTimeout);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(16,handler.MaxResponseHeadersLength);
    }
    private static int LoopbackIndex=>NetworkInterface.GetAllNetworkInterfaces()
        .Single(n=>n.NetworkInterfaceType==NetworkInterfaceType.Loopback).GetIPProperties().GetIPv4Properties()!.Index;
    [Fact] public void I05_SocketBindsBothSourceAddressAndNetworkOrderInterfaceIndex()
    {
        using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        int index=LoopbackIndex;
        ConnectivityProbe.BindInterface(socket,IPAddress.Loopback,index);
        Assert.Equal(IPAddress.Loopback,((IPEndPoint)socket.LocalEndPoint!).Address);
        // Windows sets IP_UNICAST_IF in network byte order, but getsockopt returns host byte order.
        Assert.Equal(index,(int)socket.GetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31)!);
    }
    [Fact] public async Task I07_UntrustedTlsIsRejectedWithoutChangingTheCertificateStore()
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        var server=Task.Run(async ()=>
        {
            using var tcp=await listener.AcceptTcpClientAsync(timeout.Token);
            await using var tls=new SslStream(tcp.GetStream());
            try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {ServerCertificate=certificate},timeout.Token); }
            catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException) { }
        },timeout.Token);
        var result=await ConnectivityProbe.ProbeHttps(new Uri($"https://127.0.0.1:{port}/"),[IPAddress.Loopback],LoopbackIndex,0,timeout.Token);
        Assert.Equal(Reachability.TlsFailure,result.Status);
        await server;
    }
}
