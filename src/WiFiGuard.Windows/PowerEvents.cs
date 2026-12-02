using System.Runtime.InteropServices;

namespace WiFiGuard.Windows;

public sealed class PowerEvents : IDisposable
{
    private int resumed;
    private readonly Callback callback;
    private readonly nint registration;
    public PowerEvents()
    {
        callback=(_,type,_)=> { if (type is 7 or 18) Interlocked.Exchange(ref resumed,1); return 0; };
        var parameters=new Parameters { Callback=Marshal.GetFunctionPointerForDelegate(callback) };
        if (PowerRegisterSuspendResumeNotification(2,ref parameters,out registration)!=0) registration=0;
    }
    public bool ConsumeResume()=>Interlocked.Exchange(ref resumed,0)!=0;
    public void Dispose() { if (registration!=0) PowerUnregisterSuspendResumeNotification(registration); GC.KeepAlive(callback); }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint Callback(nint context,uint type,nint setting);
    [StructLayout(LayoutKind.Sequential)] private struct Parameters { public nint Callback; public nint Context; }
    [DllImport("powrprof.dll")] private static extern uint PowerRegisterSuspendResumeNotification(uint flags,ref Parameters parameters,out nint handle);
    [DllImport("powrprof.dll")] private static extern uint PowerUnregisterSuspendResumeNotification(nint handle);
}
