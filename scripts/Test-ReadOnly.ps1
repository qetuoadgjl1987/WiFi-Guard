# Integration smoke test: no UAC, no scan, no adapter restart, no network configuration change.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$taskTemp = Join-Path ([IO.Path]::GetTempPath()) ('WiFiGuardSmoke-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskTemp | Out-Null
try {
    $taskAdapters = @((& $Exe adapters --json | ConvertFrom-Json))
    if ($LASTEXITCODE -ne 0 -or $taskAdapters.Count -lt 1) { throw 'No physical wireless adapter was enumerated.' }
    $taskAdapter = $taskAdapters[0]
    $taskConfig = Join-Path $taskTemp 'config.json'
    $taskLines = & $Exe watch --adapter $taskAdapter.interfaceGuid --config $taskConfig --samples 1 --no-scan --json
    if ($LASTEXITCODE -ne 0) { throw 'Read-only watch failed.' }
    $taskSnapshot = $taskLines | ConvertFrom-Json
    if ($taskSnapshot.adapterGuid -ne $taskAdapter.interfaceGuid -or $taskSnapshot.mode -ne 'Observe' -or
        $taskSnapshot.phase -ne 'Idle' -or $taskSnapshot.recoveryAllowed -or $null -ne $taskSnapshot.scan) {
        throw 'Observe-mode invariants failed.'
    }
    if ($taskSnapshot.health -in @('Unknown','DeviceMissing','ServiceUnavailable','PermissionRequired')) {
        throw ('Live read-only baseline is incomplete: ' + $taskSnapshot.health)
    }
    if (($taskLines -join '') -match '"(ssid|bssid|password|mac|localAddress)"') { throw 'Unexpected sensitive field.' }
    $taskNoProbe = & $Exe watch --config $taskConfig --samples 1 --no-scan --no-probe --json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or @($taskNoProbe.probes).Count -ne 0) { throw 'No-probe configuration failed.' }
    # Windows PowerShell 5.1 treats native stderr as an error record. This invocation
    # deliberately expects an error, so scope its error preference without hiding other checks.
    $taskPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $Exe watch --adapter $taskAdapter.interfaceGuid --auto-recover --recover-once 2>$null
        $taskRejectedExit = $LASTEXITCODE
    } finally { $ErrorActionPreference = $taskPreference }
    if ($taskRejectedExit -ne 2) { throw 'Mutually exclusive flags were accepted.' }
    [pscustomobject]@{ Result='Passed'; Mode=$taskSnapshot.mode; Health=$taskSnapshot.health;
        Radio=$taskSnapshot.radio; Link=$taskSnapshot.link; Targets=$taskSnapshot.probes; NoProbe=$taskNoProbe.health } | ConvertTo-Json
} finally {
    # Delete only this script's newly created and verified temporary directory, in this shell.
    $taskResolved = [IO.Path]::GetFullPath($taskTemp)
    $taskTempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (!$taskResolved.StartsWith($taskTempRoot,[StringComparison]::OrdinalIgnoreCase) -or
        !(Split-Path -Leaf $taskResolved).StartsWith('WiFiGuardSmoke-')) { throw 'Unexpected cleanup target.' }
    Remove-Item -LiteralPath $taskResolved -Recurse -Force
}
