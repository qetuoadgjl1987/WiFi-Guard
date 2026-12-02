using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace WiFiGuard.Windows;

public static class Elevation
{
    public static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public static string CurrentUser => WindowsIdentity.GetCurrent().Name;
    public static async Task<bool> LaunchAsync(IEnumerable<string> arguments)
    {
        string name=@"Local\WiFiGuard.Ready."+Guid.NewGuid().ToString("N");
        using var ready=new ReadyEvent(name);
        var info=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=true, Verb="runas", WorkingDirectory=AppContext.BaseDirectory };
        var args=new List<string>();
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase))
            args.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        args.AddRange(arguments); args.Add("--handoff"); args.Add(name);
        info.Arguments=string.Join(" ",args.Select(QuoteArgument));
        try
        {
            using var child=Process.Start(info);
            if (child is null) return false;
            return await Task.Run(()=>ready.Wait(30000));
        }
        catch (Win32Exception) { return false; }
    }
    public static string QuoteArgument(string value)
    {
        var builder=new StringBuilder("\""); int slashes=0;
        foreach (char c in value)
        {
            if (c=='\\') { slashes++; continue; }
            if (c=='"') builder.Append('\\',slashes*2+1).Append('"');
            else builder.Append('\\',slashes).Append(c);
            slashes=0;
        }
        return builder.Append('\\',slashes*2).Append('"').ToString();
    }
    public static void SignalReady(string? name)
    {
        if (name is null || !name.StartsWith(@"Local\WiFiGuard.Ready.",StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[22..],"N",out _)) return;
        nint evt=OpenEvent(2,false,name);
        if (evt==0) return;
        try { SetEvent(evt); } finally { CloseHandle(evt); }
    }
    private sealed class ReadyEvent : IDisposable
    {
        private readonly nint handle;
        public ReadyEvent(string name)
        {
            string sid=WindowsIdentity.GetCurrent().User!.Value;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{sid})",1,out var descriptor,out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var attributes=new SecurityAttributes { Length=Marshal.SizeOf<SecurityAttributes>(), Descriptor=descriptor };
                handle=CreateEvent(ref attributes,true,false,name);
                if (handle==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { LocalFree(descriptor); }
        }
        public bool Wait(uint milliseconds)=>WaitForSingleObject(handle,milliseconds)==0;
        public void Dispose()=>CloseHandle(handle);
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public nint Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text,uint revision,out nint descriptor,out uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern nint CreateEvent(ref SecurityAttributes attributes,[MarshalAs(UnmanagedType.Bool)] bool manual,[MarshalAs(UnmanagedType.Bool)] bool initial,string name);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern nint OpenEvent(uint access,[MarshalAs(UnmanagedType.Bool)] bool inherit,string name);
    [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool SetEvent(nint handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle,uint milliseconds);
    [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
