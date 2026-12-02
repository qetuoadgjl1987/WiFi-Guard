using System.Security.Principal;
using System.Text.Json;
using WiFiGuard.Core;
using WiFiGuard.Windows;

namespace WiFiGuard.Cli;

public static class ConsoleHost
{
    private static readonly JsonSerializerOptions OutputJson=new() { PropertyNamingPolicy=JsonNamingPolicy.CamelCase };
    public static async Task<int> RunAsync(CliArguments cli)
    {
        var clock=new SystemClock(); var runner=new PowerShellRunner(); var catalog=new AdapterCatalog(runner);
        if (cli.Command=="adapters")
        {
            var list=await catalog.ReadAsync(null,default);
            if (cli.Json) Console.WriteLine(JsonSerializer.Serialize(list.Adapters.Select(a=>new { interfaceGuid=a.Identity.InterfaceGuid,
                pnpDeviceId=a.Identity.PnpDeviceId, a.Name,a.Description,a.DriverVersion,a.Enabled,a.InterfaceIndex }),OutputJson));
            else
            {
                Console.WriteLine("物理无线网卡（使用 InterfaceGuid 选择）：");
                foreach (var a in list.Adapters) Console.WriteLine($"{a.Identity.InterfaceGuid:D}  {Clean(a.Name)}  {Clean(a.Description)}  驱动 {a.DriverVersion}  启用={a.Enabled}");
                if (list.Adapters.Count==0) Console.WriteLine("没有枚举到物理无线网卡。不会改用有线或虚拟网卡。");
            }
            return 0;
        }
        string userRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WiFiGuard");
        GuardOptions? configured=null;
        string configPath=cli.Config ?? Path.Combine(userRoot,$"{cli.Adapter:D}.json");
        if (File.Exists(configPath)) configured=GuardOptions.Parse(await File.ReadAllTextAsync(configPath));
        Guid targetGuid=cli.Adapter ?? configured?.AdapterGuid ?? throw new InvalidDataException("配置不存在且未指定网卡 GUID。");
        if (configured is not null && configured.AdapterGuid!=targetGuid) throw new InvalidDataException("命令参数与配置中的 GUID 不一致。");
        var initial=await catalog.ReadAsync(configured?.Identity,default);
        var matches=initial.Adapters.Where(a=>a.Identity.InterfaceGuid==targetGuid).ToArray();
        if (matches.Length!=1) throw new InvalidDataException("目标设备不存在或不唯一。请运行 adapters 后重新选择，不按名称替代。");
        var adapter=matches[0];
        if (configured is not null && !RecoveryCoordinator.SameTarget(configured.Identity,adapter.Identity))
            throw new InvalidDataException("PnP 身份与已保存配置不一致；请重新选择设备并使用新的配置文件。");
        configured ??=new GuardOptions { AdapterGuid=targetGuid, DeviceId=adapter.Identity.PnpDeviceId };
        configured.Validate();
        if (!File.Exists(configPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await using var file=new FileStream(configPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await JsonSerializer.SerializeAsync(file,configured,GuardOptions.Json);
        }
        var options=cli.NoProbe ? configured with { HttpsTargets=[] } : configured;
        var journal=new Journal(Path.Combine(userRoot,"logs"),clock);
        bool logFailed=false;
        void Log(string kind,object data)
        {
            try { journal.Write(kind,data); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { if (!logFailed) Console.Error.WriteLine("普通日志无法写入；恢复额度仍独立受保护。"); logFailed=true; }
        }
        Log("startup",new { version="0.1.0",target=targetGuid,elevated=Elevation.IsAdministrator });
        Console.Error.WriteLine($"WiFiGuard 0.1.0 | {Clean(adapter.Name)} | {targetGuid:D} | 驱动 {adapter.DriverVersion}");
        Console.Error.WriteLine($"当前用户：{Elevation.CurrentUser}；配置：{configPath}");
        Console.Error.WriteLine("开发验证版：实机断网恢复及长期稳定性尚未验收。默认观察；P 暂停/继续，R 手动恢复，A 开启自动恢复，Q 退出。");
        Console.Error.WriteLine("诊断扫描仅在持续断连时使用，Windows 可能要求位置访问；拒绝后本次运行停用恢复。日志不保存 SSID/BSSID。");
        if ((cli.AutoRecover || cli.RecoverOnce) && !Elevation.IsAdministrator)
        {
            if (await Elevation.LaunchAsync(cli.ElevatedArguments(cli.AutoRecover,configPath))) return 0;
            Console.Error.WriteLine("UAC 已取消、启动失败或未确认就绪；继续观察，不重复请求授权。");
            cli=cli with { AutoRecover=false,RecoverOnce=false };
            Log("elevation-unavailable",new { mode="Observe" });
        }
        var policy=new RecoveryPolicy(options,clock) { Administrator=Elevation.IsAdministrator };
        using var wlan=new WlanMonitor(); using var power=new PowerEvents();
        var source=new SnapshotSource(options,clock,catalog,wlan,new ConnectivityProbe());
        using var controls=new HostControls(Elevation.IsAdministrator,cli.Samples.HasValue);
        MachineLease? lease=null; RecoveryStore? store=null;
        RecoveryCoordinator? coordinator=null;
        bool PrepareRecovery()
        {
            if (!Elevation.IsAdministrator) return false;
            if (coordinator is not null) return policy.StoreHealthy;
            lease ??=new MachineLease(targetGuid);
            policy.HasMutex=lease.Acquired;
            if (!lease.Acquired) { Console.Error.WriteLine("另一实例持有此网卡的恢复锁，保持观察。"); return false; }
            try
            {
                store=new RecoveryStore(options.Identity,clock);
                var ledger=store.InitializeOrRead(); policy.LoadAttempts(ledger.Attempts.Select(a=>a.Time));
                policy.TransactionPending=ledger.Pending is not null;
                if (ledger.Pending is not null)
                {
                    policy.Lock();
                    Console.Error.WriteLine("发现未完成恢复事务；请在设备管理器检查目标是否启用。不会静默启用设备。见 README 的事务处理说明。");
                }
                policy.StoreHealthy=true;
                coordinator=new(options,clock,policy,source,store,new RecoveryExecutor(runner,options),Log);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                policy.StoreHealthy=false; policy.Lock();
                Console.Error.WriteLine("恢复额度存储缺失、损坏、时间异常或权限不安全，停用自动恢复；保持观察。");
                Log("store-unavailable",new { errorType=e.GetType().Name }); return false;
            }
        }
        if (cli.AutoRecover || cli.RecoverOnce)
        {
            if (PrepareRecovery() && cli.AutoRecover) policy.ExplicitlyEnableAuto();
        }
        Elevation.SignalReady(cli.Handoff);
        bool pendingOnce=cli.RecoverOnce;
        RunMode resumeMode=policy.Mode;
        string? lastState=null;
        int samples=0;
        long previousTick=clock.Tick;
        int pauseRevision=controls.PauseRevision;
        try
        {
            while (!controls.Quit)
            {
                if (power.ConsumeResume() || clock.Tick-previousTick>(options.PollIntervalSeconds+options.ScanTimeoutSeconds+60)*1000L)
                {
                    source.Invalidate(); policy.ResumeFromSleep();
                    Log("resume",new { graceSeconds=options.ResumeGraceSeconds });
                }
                previousTick=clock.Tick;
                if (controls.Paused && policy.Mode!=RunMode.Paused) { resumeMode=policy.Mode; policy.Mode=RunMode.Paused; policy.ResetEvidence(); }
                if (!controls.Paused && policy.Mode==RunMode.Paused) { policy.Mode=resumeMode; policy.ResetEvidence(); }
                Snapshot snapshot;
                try { snapshot=await source.CollectAsync(!cli.NoScan && !controls.Paused,true,controls.Token); }
                catch (OperationCanceledException) when (controls.Quit) { break; }
                catch (Exception e) when (e is IOException or JsonException or System.Net.NetworkInformation.NetworkInformationException or System.ComponentModel.Win32Exception)
                {
                    Console.Error.WriteLine($"采集失败：{e.GetType().Name}，错误码 {e.HResult}；本轮不会恢复。");
                    Log("collection-error",new { errorType=e.GetType().Name,errorCode=e.HResult });
                    snapshot=new() { Target=options.Identity,Utc=clock.Utc,Tick=clock.Tick,QueryFailed=true,Fresh=false };
                }
                if (controls.Paused) { policy.Mode=RunMode.Paused; policy.ResetEvidence(); }
                if (pauseRevision!=controls.PauseRevision) { policy.ResetEvidence(); pauseRevision=controls.PauseRevision; }
                var assessment=HealthEvaluator.Evaluate(snapshot,options);
                if (snapshot.UserDisconnected) { controls.Paused=true; policy.Mode=RunMode.Paused; }
                policy.Observe(snapshot,assessment);
                if (controls.TakeAuto())
                {
                    if (controls.Paused) Console.Error.WriteLine("先按 P 继续，再开启自动恢复。");
                    else if (!Elevation.IsAdministrator)
                    {
                        if (await Elevation.LaunchAsync(cli.ElevatedArguments(true,configPath))) return 0;
                        Console.Error.WriteLine("授权未完成，继续观察。");
                    }
                    else if (PrepareRecovery()) policy.ExplicitlyEnableAuto();
                }
                bool manual=pendingOnce || controls.TakeManual(); pendingOnce=false;
                if (manual && !controls.Paused && !controls.Quit && !Elevation.IsAdministrator)
                {
                    if (await Elevation.LaunchAsync(cli.ElevatedArguments(false,configPath))) return 0;
                    Console.Error.WriteLine("单次恢复授权未完成，继续观察。"); manual=false;
                }
                if (manual && Elevation.IsAdministrator) PrepareRecovery();
                var decision=policy.CanRecover(snapshot,assessment,manual);
                object View()=>new { utc=snapshot.Utc, adapterGuid=targetGuid, mode=policy.Mode.ToString(), health=assessment.Health.ToString(),
                    phase=policy.Phase.ToString(), assessment.Reason, policy.Failures, remaining=policy.StoreHealthy ? (int?)policy.Remaining : null,
                    snapshot.Enabled,radio=snapshot.Radio.ToString(),link=snapshot.Link.ToString(),snapshot.ValidIp,snapshot.DefaultRoute,snapshot.IpKnown,
                    scan=snapshot.Scan?.Status.ToString(),scanError=snapshot.Scan?.ErrorCode,generation=snapshot.Generation,
                    probes=snapshot.Probes.Select(p=>p.Status.ToString()),driverEvents=snapshot.DriverEvents.Select(e=>new {e.RecordId,e.Time,e.Provider,e.EventId,e.TargetMatched}),
                    recoveryAllowed=decision.Allowed,recoveryReason=decision.Reason };
                string state=$"{policy.Mode}|{assessment.Health}|{policy.Phase}|{assessment.Reason}|{Math.Min(policy.Failures,options.FailureThreshold)}|{snapshot.Scan?.Status}";
                if (state!=lastState) { Log("state",View()); lastState=state; }
                if (cli.Json) Console.WriteLine(JsonSerializer.Serialize(View(),OutputJson));
                else Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} [{policy.Mode}/{policy.Phase}] {assessment.Health} | {assessment.Reason} | 连续异常 {policy.Failures} | 额度 {(policy.StoreHealthy ? policy.Remaining.ToString() : "未授权/不可读")}");
                if ((manual || policy.Mode==RunMode.AutoRecover) && coordinator is not null && decision.Allowed && !controls.Quit && !controls.Paused)
                {
                    int operationRevision=controls.PauseRevision;
                    var result=await coordinator.RecoverAsync(snapshot,assessment,manual,()=>controls.Paused||controls.Quit||controls.PauseRevision!=operationRevision,controls.Token);
                    Console.Error.WriteLine($"恢复结果：{result.Detail} 指定目标可达={result.TargetReachable}");
                }
                else if (manual) Console.Error.WriteLine($"本次手动恢复未执行：{decision.Reason}");
                if (manual && cli.RecoverOnce) { policy.Mode=RunMode.Observe; cli=cli with { RecoverOnce=false }; }
                samples++;
                if (cli.Samples.HasValue && samples>=cli.Samples.Value) break;
                // Input is handled independently, so pause/exit is visible during any long query.
                try { await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds),controls.Token); }
                catch (OperationCanceledException) when (controls.Quit) { break; }
            }
            Log("exit",new { target=targetGuid,phase=policy.Phase.ToString(),pending=policy.TransactionPending });
            return 0;
        }
        finally { lease?.Dispose(); }
    }
    private static string Clean(string text)=>new(text.Where(c=>!char.IsControl(c)).ToArray());
}
