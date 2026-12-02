using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed record WifiNetwork(string Name, string Profile, uint Signal, bool Secured, bool Connected)
{
    public string SignalText => $"{Signal}%";
    public string Description => (Connected ? "已连接 · " : "") + (Secured ? "安全网络" : "开放网络");
    public string ActionText => Connected ? "已连接" : Profile.Length > 0 ? "连接" : "系统连接";
}
public sealed record WifiPanelState(bool? RadioOn, bool HardwareOff, string Message, IReadOnlyList<WifiNetwork> Networks);

public static class DesktopWifi
{
    public static async Task<WifiPanelState> ReadAsync(Guid target, bool scan, CancellationToken cancellationToken)
    {
        using var session = new Session();
        var radio = session.Radio(target);
        if (radio.HardwareOff) return new(false, true, "硬件无线已关闭，请检查飞行模式或硬件开关。", []);
        if (radio.On == false) return new(false, false, "Wi-Fi 已关闭", []);
        string message = "附近可用网络";
        if (scan)
        {
            var completion = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            Native.Callback callback = (ref Native.Notice notice, nint _) =>
            {
                if (notice.Source == 8 && notice.Guid == target && notice.Code is 7 or 8)
                    completion.TrySetResult(notice.Code == 7 ? 0u :
                        notice.Size >= 4 && notice.Data != 0 ? unchecked((uint)Marshal.ReadInt32(notice.Data)) : 31u);
            };
            uint error = Native.WlanRegisterNotification(session.Handle, 8, false, callback, 0, 0, out _);
            try
            {
                if (error == 0) error = Native.WlanScan(session.Handle, ref target, 0, 0, 0);
                if (error == 0)
                {
                    try { error = await completion.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken); }
                    catch (TimeoutException) { message = "扫描超时，下面显示 Windows 缓存的网络。"; }
                }
                if (error == 5) return new(radio.On, false, "扫描需要位置权限。请在 Windows 位置设置中允许访问后重试。", []);
                if (error != 0) message = $"扫描未完成（{error}），下面显示缓存。";
            }
            finally
            {
                Native.WlanRegisterNotification(session.Handle, 0, false, null, 0, 0, out _);
                GC.KeepAlive(callback);
            }
        }
        uint code = Native.WlanGetAvailableNetworkList(session.Handle, ref target, 0, 0, out var pointer);
        if (code == 5) return new(radio.On, false, "扫描需要位置权限。请在 Windows 位置设置中允许访问后重试。", []);
        Throw(code);
        var networks = new List<WifiNetwork>();
        try
        {
            int count = Marshal.ReadInt32(pointer);
            if (count < 0 || count > 4096) throw new IOException("无线网络列表无效。");
            for (int i = 0; i < count; i++)
            {
                var network = Marshal.PtrToStructure<Native.AvailableNetwork>(pointer + 8 + i * Marshal.SizeOf<Native.AvailableNetwork>());
                string name = Encoding.UTF8.GetString(network.Ssid.Bytes, 0, (int)Math.Min(network.Ssid.Length, 32u));
                if (string.IsNullOrWhiteSpace(name)) name = "隐藏网络";
                networks.Add(new(name, network.Profile ?? "", network.Signal, network.Security, (network.Flags & 1) != 0));
            }
        }
        finally { Native.WlanFreeMemory(pointer); }
        return new(radio.On, false, networks.Count == 0 ? "未发现网络；可打开 Wi-Fi 后重新扫描。" : message,
            networks.GroupBy(n => n.Name).Select(g => g.OrderByDescending(n => n.Connected).ThenByDescending(n => n.Profile.Length).First())
                .OrderByDescending(n => n.Connected).ThenByDescending(n => n.Signal).ToArray());
    }

    public static Task<WifiRadioSnapshot> ReadRadioAsync(Guid target, CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var session = new Session();
        return session.Radio(target);
    }, cancellationToken);

    public static async Task<RadioChangeResult> SetRadioAsync(Guid target, bool on, CancellationToken cancellationToken)
    {
        using var session = new Session();
        return await new RadioSwitchController(new RadioDevice(session, target), new SystemClock()).SetAsync(on, cancellationToken);
    }
    private sealed class RadioDevice(Session session, Guid target) : IRadioDevice
    {
        public Task<WifiRadioSnapshot> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(session.Radio(target));
        }
        public Task WriteAsync(uint phy, bool on, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = new Native.PhyState { Index = phy, Software = on ? 1u : 2u };
            var id = target;
            Throw(Native.WlanSetInterface(session.Handle, ref id, 4, (uint)Marshal.SizeOf<Native.PhyState>(), ref state, 0));
            return Task.CompletedTask;
        }
    }

    public static void Connect(Guid target, string profile)
    {
        if (string.IsNullOrWhiteSpace(profile) || profile.Length > 256) throw new InvalidDataException("没有可用的已保存配置。");
        using var session = new Session();
        var options = new Native.Connection { Mode = 0, Profile = profile, BssType = 1 };
        Throw(Native.WlanConnect(session.Handle, ref target, ref options, 0));
    }

    private static void Throw(uint code)
    {
        if (code == 5) throw new UnauthorizedAccessException("Windows 拒绝无线访问，请检查管理员及位置权限。");
        if (code != 0) throw new IOException($"无线接口操作失败（{code}）。");
    }

    private sealed class Session : IDisposable
    {
        public nint Handle { get; }
        public Session() { Throw(Native.WlanOpenHandle(2, 0, out _, out var handle)); Handle = handle; }
        public WifiRadioSnapshot Radio(Guid target)
        {
            Throw(Native.WlanQueryInterface(Handle, ref target, 4, 0, out var size, out var pointer, out _));
            try
            {
                int count = Marshal.ReadInt32(pointer);
                if (count is < 1 or > 64 || size < 4 + count * 12) throw new IOException("无线开关状态无效。");
                var states = Enumerable.Range(0, count).Select(i => Marshal.PtrToStructure<Native.PhyState>(pointer + 4 + i * 12)).ToArray();
                return new(states.Select(s => new WifiPhyRadio(s.Index, s.Software, s.Hardware)).ToArray());
            }
            finally { Native.WlanFreeMemory(pointer); }
        }
        public void Dispose() => Native.WlanCloseHandle(Handle, 0);
    }

    internal static int NetworkStructureSize => Marshal.SizeOf<Native.AvailableNetwork>();
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Ssid
        { public uint Length; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Bytes; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct AvailableNetwork
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Profile;
            public Ssid Ssid; public uint BssType, Bssids;
            [MarshalAs(UnmanagedType.Bool)] public bool Connectable;
            public uint Reason, PhyCount;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Phys;
            [MarshalAs(UnmanagedType.Bool)] public bool MorePhys;
            public uint Signal;
            [MarshalAs(UnmanagedType.Bool)] public bool Security;
            public uint Auth, Cipher, Flags, Reserved;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct PhyState { public uint Index, Software, Hardware; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct Connection
        { public uint Mode; [MarshalAs(UnmanagedType.LPWStr)] public string Profile; public nint Ssid, DesiredBssid; public uint BssType, Flags; }
        [StructLayout(LayoutKind.Sequential)] internal struct Notice
        { public uint Source, Code; public Guid Guid; public uint Size; public nint Data; }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void Callback(ref Notice notice, nint context);
        [DllImport("wlanapi.dll")] internal static extern uint WlanOpenHandle(uint version, nint reserved, out uint negotiated, out nint handle);
        [DllImport("wlanapi.dll")] internal static extern uint WlanCloseHandle(nint handle, nint reserved);
        [DllImport("wlanapi.dll")] internal static extern void WlanFreeMemory(nint pointer);
        [DllImport("wlanapi.dll")] internal static extern uint WlanQueryInterface(nint handle, ref Guid target, uint opcode, nint reserved, out uint size, out nint data, out uint valueType);
        [DllImport("wlanapi.dll")] internal static extern uint WlanSetInterface(nint handle, ref Guid target, uint opcode, uint size, ref PhyState data, nint reserved);
        [DllImport("wlanapi.dll")] internal static extern uint WlanScan(nint handle, ref Guid target, nint ssid, nint ies, nint reserved);
        [DllImport("wlanapi.dll")] internal static extern uint WlanGetAvailableNetworkList(nint handle, ref Guid target, uint flags, nint reserved, out nint list);
        [DllImport("wlanapi.dll")] internal static extern uint WlanRegisterNotification(nint handle, uint source, [MarshalAs(UnmanagedType.Bool)] bool ignore, Callback? callback, nint context, nint reserved, out uint previous);
        [DllImport("wlanapi.dll")] internal static extern uint WlanConnect(nint handle, ref Guid target, ref Connection options, nint reserved);
    }
}

public sealed class DesktopWifiDevice(AdapterIdentity target, PowerShellRunner runner, Func<string?> lastProfile) : IWifiRecoveryDevice
{
    internal const string ActionScript = """
        $r = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $g = [guid]$r.Guid
        if ($g -eq [guid]::Empty) { throw 'EmptyTarget' }
        $list = @(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq $g })
        if ($list.Count -ne 1) { throw 'TargetNotUnique' }
        $a = $list[0]
        if (!$a.HardwareInterface -or [int]$a.NdisPhysicalMedium -ne 9 -or
            !([string]$a.PnPDeviceID).Equals([string]$r.Pnp,[StringComparison]::OrdinalIgnoreCase)) { throw 'IdentityChanged' }
        if ($r.Action -eq 'Enable') {
            if ([int]$a.AdminStatus -ne 1) { Enable-NetAdapter -InputObject $a -Confirm:$false -ErrorAction Stop }
        } elseif ($r.Action -eq 'Restart') {
            Restart-NetAdapter -InputObject $a -Confirm:$false -ErrorAction Stop
        } else { throw 'InvalidAction' }
        $updated = @(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq $g })
        if ($updated.Count -ne 1 -or [int]$updated[0].AdminStatus -ne 1 -or
            !([string]$updated[0].PnPDeviceID).Equals([string]$r.Pnp,[StringComparison]::OrdinalIgnoreCase)) { throw 'StateUnconfirmed' }
        'OK'
        """;
    private async Task Run(string action)
    {
        var result = await runner.RunAsync(ActionScript,
            new { Guid = target.InterfaceGuid, Pnp = target.PnpDeviceId, Action = action }, 20, CancellationToken.None);
        if (result.TimedOut || result.ExitCode != 0 || result.Output.Trim() != "OK")
            throw new IOException("网卡操作失败或超时，无法确认状态。");
    }
    public Task EnableAdapterAsync() => Run("Enable");
    public Task RestartAdapterAsync() => Run("Restart");
    public async Task TurnRadioOnAsync()
    {
        RadioChangeResult result;
        for (int attempt = 0; ; attempt++)
        {
            try { result = await Task.Run(() => DesktopWifi.SetRadioAsync(target.InterfaceGuid, true, CancellationToken.None)); break; }
            catch (IOException) when (attempt < 4) { await Task.Delay(500); }
        }
        if (!result.Confirmed) throw new IOException(result.Message);
    }
    public Task ReconnectAsync()
    {
        string? profile = lastProfile();
        return string.IsNullOrEmpty(profile) ? Task.CompletedTask : Task.Run(() => DesktopWifi.Connect(target.InterfaceGuid, profile));
    }
}
