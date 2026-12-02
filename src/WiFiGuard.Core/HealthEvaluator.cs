namespace WiFiGuard.Core;

public static class HealthEvaluator
{
    public static Assessment Evaluate(Snapshot s, GuardOptions options)
    {
        if (!s.DevicePresent || !s.IdentityMatches) return new(Health.DeviceMissing, "目标设备不存在或身份变化，请重新选择。");
        if (!s.IdentityUnique) return new(Health.Unknown, "目标身份不唯一。");
        if (!s.Enabled || s.Radio == Radio.Off) return new(Health.RadioOffOrDisabled, "观察到无线关闭/设备禁用，尊重该状态。");
        if (!s.ServiceRunning) return new(Health.ServiceUnavailable, "WLAN AutoConfig 服务不可用。");
        if (s.QueryDenied || s.Scan?.Status == ScanStatus.AccessDenied)
            return new(Health.PermissionRequired, "检测权限不足；请检查 Windows 隐私和安全性 → 位置。");
        if (!s.Fresh || s.Radio != Radio.On || s.QueryFailed || s.Link == Link.Unknown)
            return new(Health.Unknown, "数据不完整、过期或无线状态不确定。");
        if (s.UserDisconnected) return new(Health.ConnectionIssue, "已识别的用户断开，本轮不恢复。");
        if (s.Link == Link.Connecting && !s.ConnectionGraceExpired) return new(Health.Connecting, "正在关联/认证，等待连接宽限期。");
        if (s.Link == Link.Connected)
        {
            if (!s.IpKnown) return new(Health.ConnectedUnverified, "无线已连接，IP 配置查询未完成。");
            if (!s.ValidIp || !s.DefaultRoute) return new(Health.ConnectionIssue, "已关联，但 IP 或默认路由不完整。");
            if (s.Probes.Any(p => p.Status == Reachability.Reachable)) return new(Health.Healthy, "无线已连接，指定 HTTPS 目标可达。");
            if (s.Probes.Count == 0 || s.Probes.Any(p => p.Status is Reachability.Uncertain or Reachability.NotTested))
                return new(Health.ConnectedUnverified, "无线已连接，通信尚不能确认。");
            return new(Health.InternetUnavailable, "无线关联正常，外网/DNS/门户探测异常，不重启网卡。");
        }
        var driver = s.DriverEvents.FirstOrDefault(e => e.TargetMatched &&
            e.Provider.StartsWith("Netwtw", StringComparison.OrdinalIgnoreCase) && e.EventId is 5002 or 5005 &&
            e.Time <= s.Utc && s.Utc - e.Time <= TimeSpan.FromSeconds(options.DriverEventWindowSeconds));
        if (driver is not null) return new(Health.AdapterSuspectedFault, "近期目标设备严重驱动错误且接口不可用。", $"event:{driver.RecordId}");
        var scan = s.Scan;
        if (scan is not null && scan.Correlated && scan.Generation == s.Generation &&
            scan.CompletedAt <= s.Tick && s.Tick - scan.CompletedAt <= options.PollIntervalSeconds * 1000L)
        {
            if (scan.Status == ScanStatus.TimedOut || (scan.Status == ScanStatus.Failed && scan.DeviceFailure))
                return new(Health.AdapterSuspectedFault, "本轮诊断扫描设备失败/超时。", $"scan:{scan.Id}");
            if (scan.Status == ScanStatus.SuccessEmpty) return new(Health.NoVisibleNetworks, "扫描成功，但没有可用网络；空列表不触发自动恢复。");
            if (scan.Status == ScanStatus.SuccessWithNetworks) return new(Health.ConnectionIssue, "能发现网络，但尚未连接。");
        }
        return s.ConnectionGraceExpired ? new(Health.ConnectionIssue,"连接宽限期结束，尚未成功关联；检查认证和连接配置。") :
            new(Health.Unknown, "未连接，尚无有效且可归因于设备的故障证据。");
    }
}
