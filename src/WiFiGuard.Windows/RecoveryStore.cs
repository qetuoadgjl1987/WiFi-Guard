using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Runtime.InteropServices;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed class RecoveryStore : IRecoveryStore
{
    private readonly string directory;
    private readonly string path;
    private readonly string marker;
    private readonly AdapterIdentity identity;
    private readonly IClock clock;
    private readonly bool secure;
    private readonly Guid bootId=ReadBootId();
    public RecoveryStore(AdapterIdentity identity, IClock clock, string? testDirectory = null)
    {
        this.identity = identity; this.clock = clock; secure = testDirectory is null;
        directory = testDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"WiFiGuard");
        path = Path.Combine(directory,identity.InterfaceGuid.ToString("D")+".json");
        marker = Path.Combine(directory,identity.InterfaceGuid.ToString("D")+".initialized");
    }
    public RecoveryLedger InitializeOrRead()
    {
        if (secure && !Elevation.IsAdministrator) throw new UnauthorizedAccessException("恢复存储仅管理员可初始化。");
        if (!Directory.Exists(directory))
        {
            if (secure) new DirectoryInfo(directory).Create(RestrictedSecurity());
            else Directory.CreateDirectory(directory);
        }
        CheckDirectory();
        bool initialized = File.Exists(marker), exists = File.Exists(path);
        if (initialized != exists) throw new InvalidDataException("初始化标记与额度记录不一致，禁止自动恢复。");
        if (initialized) return Read();
        var first = new RecoveryLedger { Target = identity, SavedUtc = clock.Utc, Attempts = [] };
        Write(first);
        // If a crash occurs between ledger and marker, the next start fails closed.
        using (var stream = new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
        { stream.Write("WiFiGuard-v1"u8); stream.Flush(true); }
        return Read();
    }
    public RecoveryLedger Read()
    {
        CheckDirectory();
        if (!File.Exists(marker) || File.ReadAllText(marker) != "WiFiGuard-v1") throw new InvalidDataException("初始化标记缺失或损坏。");
        RejectLink(path); RejectLink(marker);
        if (new FileInfo(path).Length > 128*1024) throw new InvalidDataException("额度记录过大。");
        var data = JsonSerializer.Deserialize<RecoveryLedger>(File.ReadAllText(path),GuardOptions.Json) ?? throw new InvalidDataException("额度记录为空。");
        Validate(data);
        return data;
    }
    private void Validate(RecoveryLedger data)
    {
        if (data.Version != 1 || data.BootId==Guid.Empty || data.SavedTick<0 ||
            (data.BootId==bootId && (clock.Tick<data.SavedTick || Math.Abs((clock.Utc-data.SavedUtc).TotalMilliseconds-(clock.Tick-data.SavedTick))>5000)) ||
            data.Target is null || !RecoveryCoordinator.SameTarget(data.Target,identity) || data.Attempts is null ||
            data.SavedUtc > clock.Utc || data.SavedUtc < DateTimeOffset.UnixEpoch || data.Attempts.Count > 100 ||
            data.Attempts.Any(a=>a is null || a.Id==Guid.Empty || a.Time>data.SavedUtc || a.Time<DateTimeOffset.UnixEpoch ||
                a.Outcome is not ("Started" or "Unknown" or "Failed" or "WirelessRestored")) ||
            data.Attempts.Select(a=>a.Id).Distinct().Count()!=data.Attempts.Count ||
            (data.Pending is not null && (!data.Pending.WasEnabled || data.Pending.StartedUtc>data.SavedUtc ||
                !data.Attempts.Any(a=>a.Id==data.Pending.Id && a.Time==data.Pending.StartedUtc))) ||
            data.Attempts.Any(a=>a.Outcome is "Started" or "Unknown" && data.Pending?.Id!=a.Id))
            throw new InvalidDataException("额度记录损坏、设备身份变化或系统时间回退。");
    }
    public void Write(RecoveryLedger ledger)
    {
        ledger=ledger with { BootId=bootId,SavedTick=clock.Tick };
        CheckDirectory(); Validate(ledger); RejectLink(path);
        var temporary = Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using (var stream = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            { JsonSerializer.Serialize(stream,ledger,GuardOptions.Json); stream.Flush(true); }
            File.Move(temporary,path,true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void CheckDirectory()
    {
        RejectLink(directory);
        if (secure)
        {
            var info = new DirectoryInfo(directory);
            var acl = info.GetAccessControl();
            if (!acl.AreAccessRulesProtected) throw new UnauthorizedAccessException("恢复目录权限未隔离。");
            var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier ?? throw new UnauthorizedAccessException("恢复目录缺少所有者。");
            if (owner.Value is not ("S-1-5-32-544" or "S-1-5-18")) throw new UnauthorizedAccessException("恢复目录所有者不可信。");
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))
                if (rule.AccessControlType==AccessControlType.Allow &&
                    ((SecurityIdentifier)rule.IdentityReference).Value is not ("S-1-5-32-544" or "S-1-5-18"))
                    throw new UnauthorizedAccessException("恢复目录存在非管理员访问授权。");
        }
    }
    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new UnauthorizedAccessException("恢复存储不能是链接或重解析点。");
    }
    private static DirectorySecurity RestrictedSecurity()
    {
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true,false);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        security.SetOwner(admins);
        foreach (var sid in new[] { admins,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null) })
            security.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        return security;
    }
    private static Guid ReadBootId()
    {
        // Stable across processes in the same boot, unlike a wall-clock-derived boot timestamp.
        var status=NtQuerySystemInformation(90,out var boot,Marshal.SizeOf<BootEnvironment>(),out _);
        if (status!=0 || boot.Identifier==Guid.Empty) throw new IOException("无法读取启动会话标识，停用自动恢复。");
        return boot.Identifier;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BootEnvironment { public Guid Identifier; public uint FirmwareType; public ulong BootFlags; }
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int informationClass,out BootEnvironment information,int size,out int returned);
}
