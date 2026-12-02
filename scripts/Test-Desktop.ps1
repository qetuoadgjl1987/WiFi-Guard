# UI interactions use sample data. Diagnostics are read-only; no task is registered and no Wi-Fi state changes.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$taskExe = (Resolve-Path -LiteralPath $Exe).Path
$taskFolder = Join-Path ([IO.Path]::GetTempPath()) ('WiFiGuardDesktopTest-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskFolder | Out-Null
try {
    foreach ($taskMode in @('ui-smoke', 'diagnostics', 'live-smoke')) {
        $taskOutput = Join-Path $taskFolder $(if ($taskMode -eq 'ui-smoke') { 'preview.png' } else { $taskMode + '.json' })
        $taskProcess = Start-Process -FilePath $taskExe -ArgumentList @('--' + $taskMode, '--output', ('"' + $taskOutput + '"')) -WindowStyle Hidden -PassThru
        if (!$taskProcess.WaitForExit(45000)) { throw ('Desktop check timed out: ' + $taskMode) }
        if ($taskProcess.ExitCode -ne 0) { throw ('Desktop check failed: ' + $taskMode) }
        $taskResultPath = $(if ($taskMode -eq 'ui-smoke') { $taskOutput + '.result.json' } else { $taskOutput })
        $taskResult = Get-Content -LiteralPath $taskResultPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($taskResult.result -ne 'passed' -or $taskResult.networkMutations -ne 0) { throw 'Unexpected desktop check result.' }
        if ($taskMode -ne 'ui-smoke') { $taskResult | ConvertTo-Json -Depth 5 }
    }
    Write-Output 'PASS: desktop UI/tray/settings/help and read-only native Wi-Fi/HTTP/Ping diagnostics.'
} finally {
    $taskResolved = [IO.Path]::GetFullPath($taskFolder)
    $taskTempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (!$taskResolved.StartsWith($taskTempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        !(Split-Path -Leaf $taskResolved).StartsWith('WiFiGuardDesktopTest-')) { throw 'Unexpected cleanup target.' }
    Remove-Item -LiteralPath $taskResolved -Recurse -Force
}
