using System.Text.Json;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed record CatalogResult(IReadOnlyList<Adapter> Adapters, bool ServiceRunning, IReadOnlyList<DriverEvent> Events);
public interface IAdapterCatalog { Task<CatalogResult> ReadAsync(AdapterIdentity? target,CancellationToken cancellationToken); }
public sealed class AdapterCatalog(PowerShellRunner runner) : IAdapterCatalog
{
    // No names, paths, or configuration strings are interpolated into this script.
    internal const string ReadScript = """
        $request = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $g = [guid]$request.Guid
        $devices = @(Get-CimInstance Win32_NetworkAdapter)
        $adapters = @(Get-NetAdapter -IncludeHidden | Where-Object { $_.HardwareInterface -and [int]$_.NdisPhysicalMedium -eq 9 } | ForEach-Object {
            $a = $_
            $p = @($devices | Where-Object { $_.GUID -and [guid]$_.GUID -eq [guid]$a.InterfaceGuid })
            [pscustomobject]@{ Guid=[string]$a.InterfaceGuid; Pnp=[string]$a.PnPDeviceID; Name=[string]$a.Name;
                Description=[string]$a.InterfaceDescription; Driver=[string]$a.DriverVersion;
                Enabled=([int]$a.AdminStatus -eq 1); Index=[int]$a.ifIndex;
                Problem=$(if ($p.Count -eq 1) {[int]$p[0].ConfigManagerErrorCode} else {-1}) }
        })
        $events = @()
        if ($g -ne [guid]::Empty) {
            try {
                $events = @(Get-WinEvent -FilterHashtable @{LogName='System';Id=5002,5005;StartTime=[DateTime]::Now.AddSeconds(-120)} -MaxEvents 64 -ErrorAction Stop |
                    Where-Object { $_.ProviderName -like 'Netwtw*' } | ForEach-Object {
                        $e = $_; $xml = [xml]$e.ToXml()
                        $fields = @($xml.Event.EventData.Data | ForEach-Object { [string]$_.'#text' })
                        $matched = $false
                        foreach ($v in $fields) {
                            $eventGuid = [guid]::Empty
                            if ([guid]::TryParse($v, [ref]$eventGuid) -and $eventGuid -eq $g) { $matched = $true }
                            if ($v -and $v.Equals([string]$request.Pnp,[StringComparison]::OrdinalIgnoreCase)) { $matched = $true }
                        }
                        [pscustomobject]@{ RecordId=[long]$e.RecordId; Time=$e.TimeCreated.ToUniversalTime().ToString('o');
                            Provider=[string]$e.ProviderName; EventId=[int]$e.Id; TargetMatched=$matched }
                    })
            } catch { $events = @() }
        }
        [pscustomobject]@{ Adapters=$adapters; ServiceRunning=((Get-Service WlanSvc).Status -eq 'Running'); Events=$events } | ConvertTo-Json -Depth 5 -Compress
        """;
    public async Task<CatalogResult> ReadAsync(AdapterIdentity? target, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(ReadScript,new { Guid = target?.InterfaceGuid ?? Guid.Empty, Pnp = target?.PnpDeviceId ?? "" },15,cancellationToken);
        if (result.TimedOut || result.ExitCode != 0) throw new IOException("设备目录查询失败/超时。");
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        var adapters = root.GetProperty("Adapters").EnumerateArray().Select(a => new Adapter(
            new(Guid.Parse(a.GetProperty("Guid").GetString()!),a.GetProperty("Pnp").GetString()!),
            a.GetProperty("Name").GetString()!,a.GetProperty("Description").GetString()!,a.GetProperty("Driver").GetString()!,
            a.GetProperty("Enabled").GetBoolean(),true,a.GetProperty("Index").GetInt32(),a.GetProperty("Problem").GetInt32())).ToArray();
        var events = root.GetProperty("Events").EnumerateArray().Select(e=>new DriverEvent(e.GetProperty("RecordId").GetInt64(),
            DateTimeOffset.Parse(e.GetProperty("Time").GetString()!),e.GetProperty("Provider").GetString()!,
            e.GetProperty("EventId").GetInt32(),e.GetProperty("TargetMatched").GetBoolean())).ToArray();
        return new(adapters,root.GetProperty("ServiceRunning").GetBoolean(),events);
    }
}
