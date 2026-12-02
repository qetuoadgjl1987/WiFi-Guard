using System.Runtime.InteropServices;
using System.Threading.Channels;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed record WlanReading(Radio Radio, Link Link, uint Error, int Generation);
public sealed record WlanNotice(Guid Interface, uint Code, long Tick, int Generation, uint Reason);
public interface IWlanMonitor
{
    int Generation { get; }
    WlanReading Read(Guid target);
    void Invalidate();
    Task<ScanSample> ScanAsync(Guid target,int timeoutSeconds,CancellationToken cancellationToken);
}

// Independently testable notification correlation. Native notifications do not carry an app request id.
public sealed class ScanCorrelation(Guid target, int generation, long started)
{
    public bool Completed { get; private set; }
    public WlanNotice? Accepted { get; private set; }
    public bool Accept(WlanNotice notice)
    {
        if (Completed || notice.Interface!=target || notice.Generation!=generation || notice.Tick<started || notice.Code is not (7 or 8)) return false;
        Accepted = notice; Completed = true; return true;
    }
}

public sealed class WlanMonitor : IWlanMonitor, IDisposable
{
    private nint handle;
    private int generation;
    private readonly Native.NotificationCallback callback;
    private readonly Channel<WlanNotice> notices = Channel.CreateBounded<WlanNotice>(new BoundedChannelOptions(256) { FullMode=BoundedChannelFullMode.Wait });
    private int noticeOverflow;
    private long uncertainUntil;
    private bool disposed;
    public int Generation => Volatile.Read(ref generation);
    public WlanMonitor() { callback = OnNotice; Open(); }
    private void Open()
    {
        uint result = Native.WlanOpenHandle(2,0,out _,out handle);
        if (result!=0) { handle=0; return; }
        result = Native.WlanRegisterNotification(handle,8,false,callback,0,0,out _);
        if (result!=0) { Native.WlanCloseHandle(handle,0); handle=0; }
    }
    public void Invalidate()
    {
        Interlocked.Increment(ref generation);
        if (handle!=0) Native.WlanCloseHandle(handle,0);
        handle=0; while (notices.Reader.TryRead(out _)) { }
        uncertainUntil = Environment.TickCount64 + 15000;
        if (!disposed) Open();
    }
    private void OnNotice(ref Native.Notification data, nint context)
    {
        if (data.Source!=8) return;
        uint reason = data.Code==8 && data.DataSize>=4 && data.Data!=0 ? unchecked((uint)Marshal.ReadInt32(data.Data)) : 0;
        // The callback only publishes data; all interpretation and work occurs on the coordinator loop.
        if (!notices.Writer.TryWrite(new(data.InterfaceGuid,data.Code,Environment.TickCount64,Generation,reason))) Interlocked.Exchange(ref noticeOverflow,1);
    }
    private bool Drain(Guid target)
    {
        bool changed = Interlocked.Exchange(ref noticeOverflow,0)!=0;
        while (notices.Reader.TryRead(out var item))
        {
            if (item.Interface!=target) continue;
            if (item.Code is 13 or 14) changed = true;
            if (item.Code is 7 or 8) uncertainUntil = Environment.TickCount64+15000;
        }
        if (changed) { Interlocked.Increment(ref generation); uncertainUntil=Environment.TickCount64+15000; }
        return changed;
    }
    public WlanReading Read(Guid target)
    {
        Drain(target);
        if (handle==0) Open();
        if (handle==0) return new(Radio.Unknown,Link.Unknown,1062,Generation);
        var code = Native.WlanEnumInterfaces(handle,0,out var list);
        if (code!=0)
        {
            if (code is 6 or 1062) Invalidate();
            return new(Radio.Unknown,Link.Unknown,code,Generation);
        }
        Link link = Link.Unknown;
        bool found = false;
        try
        {
            int count = Marshal.ReadInt32(list);
            if (count<0 || count>1024) return new(Radio.Unknown,Link.Unknown,13,Generation);
            for (int i=0;i<count;i++)
            {
                var info = Marshal.PtrToStructure<Native.InterfaceInfo>(list+8+i*Marshal.SizeOf<Native.InterfaceInfo>());
                if (info.Guid!=target) continue;
                if (found) return new(Radio.Unknown,Link.Unknown,13,Generation);
                found = true;
                link = info.State switch { 0 => Link.NotReady, 1 or 2 => Link.Connected, 3 or 5 or 6 or 7 => Link.Connecting, 4 => Link.Disconnected, _ => Link.Unknown };
            }
        }
        finally { Native.WlanFreeMemory(list); }
        if (!found) return new(Radio.Unknown,Link.Unknown,1168,Generation);
        code = Native.WlanQueryInterface(handle,ref target,4,0,out var size,out var radio,out _);
        if (code!=0)
        {
            if (code is 6 or 1062) Invalidate();
            return new(Radio.Unknown,link,code,Generation);
        }
        try
        {
            int count=Marshal.ReadInt32(radio);
            if (count<1 || count>64 || size<4+count*12) return new(Radio.Unknown,link,13,Generation);
            var states = new List<(uint Software,uint Hardware)>();
            for (int i=0;i<count;i++) states.Add((unchecked((uint)Marshal.ReadInt32(radio,4+i*12+4)),unchecked((uint)Marshal.ReadInt32(radio,4+i*12+8))));
            return new(ReduceRadio(states),link,0,Generation);
        }
        finally { Native.WlanFreeMemory(radio); }
    }
    public static Radio ReduceRadio(IReadOnlyList<(uint Software,uint Hardware)> states)
    {
        if (states.Count==0 || states.Any(s=>s.Software is not (1 or 2) || s.Hardware is not (1 or 2))) return Radio.Unknown;
        if (states.All(s=>s is (1,1))) return Radio.On;
        if (states.Select(s=>s).Distinct().Count()==1) return Radio.Off;
        return Radio.Unknown;
    }
    public async Task<ScanSample> ScanAsync(Guid target, int timeoutSeconds, CancellationToken cancellationToken)
    {
        long started=Environment.TickCount64;
        Drain(target);
        int currentGeneration=Generation;
        ScanSample Result(ScanStatus state,uint error=0,bool device=false,bool correlated=true) =>
            new(Guid.NewGuid(),state,Environment.TickCount64,currentGeneration,error,device,correlated);
        if (handle==0) return Result(ScanStatus.Unavailable,1062);
        if (started<uncertainUntil) return Result(ScanStatus.Uncertain,correlated:false);
        // Prevent concurrent scans by other WiFiGuard observer instances (thread-independent semaphore).
        using var scanLock = OpenScanLock(target);
        if (scanLock is null) return Result(ScanStatus.Uncertain,correlated:false);
        bool acquired;
        try { acquired=scanLock.WaitOne(0); } catch (UnauthorizedAccessException) { return Result(ScanStatus.Uncertain,correlated:false); }
        if (!acquired) return Result(ScanStatus.Uncertain,correlated:false);
        try
        {
            var correlation = new ScanCorrelation(target,currentGeneration,started);
            var error=Native.WlanScan(handle,ref target,0,0,0);
            if (error!=0) return Result(error==5 ? ScanStatus.AccessDenied : ScanStatus.Failed,error,IsDeviceError(error));
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                while (await notices.Reader.WaitToReadAsync(deadline.Token))
                {
                    if (Interlocked.Exchange(ref noticeOverflow,0)!=0)
                    { Interlocked.Increment(ref generation); return Result(ScanStatus.Uncertain,correlated:false); }
                    while (notices.Reader.TryRead(out var n))
                    {
                        if (n.Interface==target && n.Code is 9 or 10 or 11 or 13 or 14 or 20 or 21)
                        { Interlocked.Increment(ref generation); return Result(ScanStatus.Uncertain,correlated:false); }
                        if (!correlation.Accept(n)) continue;
                        if (Generation!=currentGeneration) return Result(ScanStatus.Uncertain,correlated:false);
                        if (n.Code==8) return Result(n.Reason==5 ? ScanStatus.AccessDenied : ScanStatus.Failed,n.Reason,IsDeviceError(n.Reason));
                        error=Native.WlanGetAvailableNetworkList(handle,ref target,0,0,out var networks);
                        if (error!=0) return Result(error==5 ? ScanStatus.AccessDenied : ScanStatus.Unavailable,error);
                        try { return Result(Marshal.ReadInt32(networks)>0 ? ScanStatus.SuccessWithNetworks : ScanStatus.SuccessEmpty); }
                        finally { Native.WlanFreeMemory(networks); }
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Ignore late notifications from this request during the following quiet period.
                uncertainUntil=Environment.TickCount64+15000;
                return Result(ScanStatus.TimedOut,1460,correlated:Generation==currentGeneration);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Result(ScanStatus.Uncertain,correlated:false);
        }
        finally { scanLock.Release(); }
    }
    public static bool IsDeviceError(uint error) => error is 21 or 31 or 1167;
    private static Semaphore? OpenScanLock(Guid target)
    {
        try { return new Semaphore(1,1,@"Global\WiFiGuard.Scan."+target.ToString("N")); }
        catch (UnauthorizedAccessException) { return null; }
    }
    public void Dispose()
    {
        disposed=true;
        if (handle!=0) Native.WlanCloseHandle(handle,0);
        handle=0; GC.KeepAlive(callback);
    }
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] internal struct InterfaceInfo
        { public Guid Guid; [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)] public string Description; public uint State; }
        [StructLayout(LayoutKind.Sequential)] internal struct Notification
        { public uint Source; public uint Code; public Guid InterfaceGuid; public uint DataSize; public nint Data; }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void NotificationCallback(ref Notification data,nint context);
        [DllImport("wlanapi.dll")] internal static extern uint WlanOpenHandle(uint version,nint reserved,out uint negotiated,out nint handle);
        [DllImport("wlanapi.dll")] internal static extern uint WlanCloseHandle(nint handle,nint reserved);
        [DllImport("wlanapi.dll")] internal static extern uint WlanEnumInterfaces(nint handle,nint reserved,out nint list);
        [DllImport("wlanapi.dll")] internal static extern void WlanFreeMemory(nint memory);
        [DllImport("wlanapi.dll")] internal static extern uint WlanQueryInterface(nint handle,ref Guid target,uint opcode,nint reserved,out uint size,out nint data,out uint valueType);
        [DllImport("wlanapi.dll")] internal static extern uint WlanScan(nint handle,ref Guid target,nint ssid,nint ies,nint reserved);
        [DllImport("wlanapi.dll")] internal static extern uint WlanGetAvailableNetworkList(nint handle,ref Guid target,uint flags,nint reserved,out nint list);
        [DllImport("wlanapi.dll")] internal static extern uint WlanRegisterNotification(nint handle,uint source,[MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicates,NotificationCallback callback,nint context,nint reserved,out uint previous);
    }
}
