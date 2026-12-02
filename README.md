# WiFiGuard 简版

**每隔 60 秒检查一次互联网，连接失败就重启 Wi-Fi。**

## 怎么使用

1. 解压 `artifacts/wifi-guard-0.2.0-win-x64.zip`。
2. 双击里面的 `wifi-guard.exe`。
3. 在 Windows 管理员授权窗口选择“是”。
4. 保持程序窗口打开。按 `Q` 或 `Ctrl+C` 停止。

只有一块无线网卡时会自动选择，不需要填写网卡 GUID 或配置文件。存在多块无线网卡时，按提示输入编号。

窗口会显示：

```text
网络正常。
无法连接互联网，正在重启 Wi-Fi……
Wi-Fi 已重启，60 秒后再次检查互联网。
```

一次检测先尝试百度，失败后再试微软，每个地址最多等 5 秒。任意一个能访问就继续等待；两个都失败才重启一次网卡。每轮结束后等待 60 秒，不会连续立刻重启。

程序按你的要求只看“这台电脑能否访问互联网”，使用系统当前的网络和代理。路由器或宽带断网时也会触发重启，但重启电脑的 Wi-Fi 不能修复上游断网；这种情况下可先退出程序。有线网络或 VPN 仍能上网时，会判为网络正常。

## 两个可选用法

在程序所在目录打开 PowerShell：

```powershell
# 改为每 120 秒检测一次
.\wifi-guard.exe --interval 120

# 只检查一次，不重启 Wi-Fi，也不申请管理员权限
.\wifi-guard.exe --check
```

重启失败或无法确认网卡已重新启用时，程序会停止并提示检查设备管理器。想主动关闭 Wi-Fi 时，先退出程序。

## 开发与验证

版本：0.2.0。自动测试和本机只读联网检查结果见 [实施验证记录](docs/实施验证记录.md)。实际故障恢复仍需在断网时验证；本次开发验证没有重启本机 Wi-Fi，也没有启动常驻自动恢复。

- [简版技术方案](docs/技术方案.md)
- [测试清单](docs/测试验收计划.md)
- [人工验收步骤](docs/人工验收步骤.md)

安装 .NET 10 SDK 后执行：

```powershell
dotnet test WiFiGuard.slnx -c Release
dotnet publish src/WiFiGuard.Cli/WiFiGuard.Cli.csproj -c Release -r win-x64 --self-contained true -o artifacts/wifi-guard-win-x64
```
