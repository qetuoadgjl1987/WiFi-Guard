using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed record IpSummary(bool ValidIp, bool DefaultRoute, IReadOnlyList<ProbeResult> Targets, ProbeResult Gateway);
public interface IConnectivityProbe
{
    Task<IpSummary> ReadAsync(AdapterIdentity identity,string[] targets,bool probe,CancellationToken cancellationToken);
}
public sealed class ConnectivityProbe : IConnectivityProbe
{
    public async Task<IpSummary> ReadAsync(AdapterIdentity identity, string[] targets, bool probe, CancellationToken cancellationToken)
    {
        var interfaces=NetworkInterface.GetAllNetworkInterfaces();
        var matches=interfaces.Where(n=>Guid.TryParse(n.Id,out var id) && id==identity.InterfaceGuid).ToArray();
        if (matches.Length!=1) return new(false,false,[],new(Reachability.Uncertain,"接口无法唯一定位"));
        var nic=matches[0]; var properties=nic.GetIPProperties();
        var sources=properties.UnicastAddresses.Select(a=>a.Address).Where(ValidAddress).ToArray();
        var gateways=properties.GatewayAddresses.Select(g=>g.Address).Where(ValidGateway).ToArray();
        bool valid=sources.Length>0, route=gateways.Length>0;
        if (!probe || !valid || !route) return new(valid,route,[],new(Reachability.NotTested,"尚未探测"));
        if (interfaces.Any(n=>n.OperationalStatus==OperationalStatus.Up &&
            (n.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp || KnownTunnel(n.Description))))
            return new(valid,route,[new(Reachability.Uncertain,"VPN/隧道存在，通信归属不确定")],new(Reachability.NotTested,"未探测"));
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        int v4=0,v6=0;
        // A disabled address family throws ERROR_NOT_SUPPORTED; it must not discard the other family.
        if (nic.Supports(NetworkInterfaceComponent.IPv4))
            try { v4=properties.GetIPv4Properties()?.Index ?? 0; } catch (NetworkInformationException) { }
        if (nic.Supports(NetworkInterfaceComponent.IPv6))
            try { v6=properties.GetIPv6Properties()?.Index ?? 0; } catch (NetworkInformationException) { }
        var probes=targets.Select(t=>ProbeHttps(new Uri(t),sources,v4,v6,deadline.Token)).ToArray();
        var gateway=ProbeGateway(sources,gateways,cancellationToken);
        var results=await Task.WhenAll(probes);
        return new(valid,route,results,await gateway);
    }
    internal static bool ValidAddress(IPAddress address) => !IPAddress.IsLoopback(address) &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6LinkLocal &&
        !(address.AddressFamily==AddressFamily.InterNetwork && address.GetAddressBytes() is [169,254,_,_]);
    public static bool ValidGateway(IPAddress address)=>!IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any);
    public static bool KnownTunnel(string description)=>new[] { "WireGuard","Wintun","TAP-Windows","OpenVPN","Tailscale","ZeroTier","Fortinet","GlobalProtect","VPN" }
        .Any(token=>description.Contains(token,StringComparison.OrdinalIgnoreCase));
    internal static async Task<ProbeResult> ProbeHttps(Uri target, IPAddress[] sources, int v4, int v6, CancellationToken cancellationToken)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        using var handler=CreateHandler();
        handler.ConnectCallback=async (context,ct)=>
        {
            IPAddress[] addresses;
            try { addresses=await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host,ct); }
            catch (SocketException e) { throw new ProbeException(Reachability.DnsFailure,e); }
            Exception? last=null;
            foreach (var destination in addresses)
            {
                var source=sources.FirstOrDefault(a=>a.AddressFamily==destination.AddressFamily);
                int index=destination.AddressFamily==AddressFamily.InterNetwork ? v4 : v6;
                if (source is null || index<=0) continue;
                // If Windows chooses a VPN or another adapter, a bound socket cannot establish reliable attribution.
                if (!BestInterfaceMatches(destination,index)) { last=new ProbeException(Reachability.Uncertain); continue; }
                var socket=new Socket(destination.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                try
                {
                    BindInterface(socket,source,index);
                    await socket.ConnectAsync(destination,context.DnsEndPoint.Port,ct);
                    if (socket.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(source) || !BestInterfaceMatches(destination,index))
                        throw new ProbeException(Reachability.Uncertain);
                    return new NetworkStream(socket,ownsSocket:true);
                }
                catch (Exception e) when (e is SocketException or ProbeException) { socket.Dispose(); last=e; }
                catch { socket.Dispose(); throw; }
            }
            throw last ?? new ProbeException(Reachability.Uncertain);
        };
        using var client=new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,target);
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            // Body is never read or retained. TLS is validated by the standard handler.
            int status=(int)response.StatusCode;
            return new(status is >=200 and <=299 ? Reachability.Reachable : status is >=300 and <=399 ? Reachability.Redirected : Reachability.Failed,$"HTTP {status}");
        }
        catch (HttpRequestException e)
        {
            for (Exception? inner=e;inner is not null;inner=inner.InnerException)
                if (inner is ProbeException p) return new(p.Status,p.Status.ToString());
            return new(e.HttpRequestError==HttpRequestError.SecureConnectionError ? Reachability.TlsFailure :
                e.HttpRequestError==HttpRequestError.NameResolutionError ? Reachability.DnsFailure : Reachability.Failed,e.HttpRequestError.ToString());
        }
        catch (OperationCanceledException) { return new(Reachability.Failed,"探测超时/取消"); }
    }
    public static void BindInterface(Socket socket, IPAddress source, int index)
    {
        if (index<=0 || source.AddressFamily!=socket.AddressFamily) throw new ArgumentException("接口/地址族无效。");
        if (socket.AddressFamily==AddressFamily.InterNetwork)
            socket.SetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31,IPAddress.HostToNetworkOrder(index)); // IP_UNICAST_IF (Windows)
        else socket.SetSocketOption(SocketOptionLevel.IPv6,(SocketOptionName)31,index); // IPV6_UNICAST_IF
        socket.Bind(new IPEndPoint(source,0));
    }
    internal static SocketsHttpHandler CreateHandler()=>new() { AllowAutoRedirect=false,UseProxy=false,UseCookies=false,
        MaxResponseHeadersLength=16,MaxResponseDrainSize=0,ResponseDrainTimeout=TimeSpan.Zero,
        ConnectTimeout=TimeSpan.FromSeconds(3),AutomaticDecompression=DecompressionMethods.None };
    private static bool BestInterfaceMatches(IPAddress destination,int index)
    {
        byte[] address=destination.AddressFamily==AddressFamily.InterNetwork ? new byte[16] : new byte[28];
        BinaryPrimitives.WriteUInt16LittleEndian(address,(ushort)destination.AddressFamily);
        destination.GetAddressBytes().CopyTo(address,destination.AddressFamily==AddressFamily.InterNetwork ? 4 : 8);
        if (destination.AddressFamily==AddressFamily.InterNetworkV6) BinaryPrimitives.WriteUInt32LittleEndian(address.AsSpan(24),(uint)destination.ScopeId);
        return GetBestInterfaceEx(address,out var best)==0 && best==index;
    }
    private static async Task<ProbeResult> ProbeGateway(IPAddress[] sources,IPAddress[] gateways,CancellationToken cancellationToken)
    {
        var gateway=gateways.FirstOrDefault(a=>a.AddressFamily==AddressFamily.InterNetwork);
        var source=sources.FirstOrDefault(a=>a.AddressFamily==AddressFamily.InterNetwork);
        if (gateway is null || source is null) return new(Reachability.NotTested,"未配置 IPv4 网关探测");
        return await Task.Run(()=>
        {
            nint handle=IcmpCreateFile(); if (handle==new nint(-1)) return new ProbeResult(Reachability.Uncertain,"ICMP 不可用");
            try
            {
                byte[] reply=new byte[256];
                uint count=IcmpSendEcho2Ex(handle,0,0,0,BitConverter.ToUInt32(source.GetAddressBytes()),BitConverter.ToUInt32(gateway.GetAddressBytes()),[],0,0,reply,256,700);
                return new ProbeResult(count>0 && BitConverter.ToUInt32(reply,4)==0 ? Reachability.Reachable : Reachability.Uncertain,"ICMP 仅作辅助，失败不证明断网");
            }
            finally { IcmpCloseHandle(handle); }
        },cancellationToken);
    }
    private sealed class ProbeException(Reachability status,Exception? inner=null) : IOException("Probe attribution",inner) { public Reachability Status { get; }=status; }
    [DllImport("iphlpapi.dll")] private static extern uint GetBestInterfaceEx(byte[] destination,out uint index);
    [DllImport("iphlpapi.dll")] private static extern nint IcmpCreateFile();
    [DllImport("iphlpapi.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool IcmpCloseHandle(nint handle);
    [DllImport("iphlpapi.dll")] private static extern uint IcmpSendEcho2Ex(nint handle,nint evt,nint apc,nint context,uint source,uint destination,byte[] request,ushort requestSize,nint options,byte[] reply,uint size,uint timeout);
}
