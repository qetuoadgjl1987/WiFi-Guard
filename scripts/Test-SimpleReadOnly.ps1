# Does not request UAC or restart an adapter, even when the internet check fails.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$taskVersion = & $Exe --version
if ($LASTEXITCODE -ne 0 -or $taskVersion -ne '0.2.0') { throw 'Unexpected executable version.' }
$taskOutput = & $Exe --check
$taskCheckCode = $LASTEXITCODE
if ($taskCheckCode -notin @(0,3)) { throw 'Read-only check did not complete.' }
if (($taskOutput -join "`n") -notmatch '本次仅检查一次，不重启 Wi-Fi') { throw 'Read-only mode was not reported.' }
$taskSavedPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Continue'
    & $Exe --interval 0 2>$null
    $taskInvalidCode = $LASTEXITCODE
} finally { $ErrorActionPreference = $taskSavedPreference }
if ($taskInvalidCode -ne 2) { throw 'Invalid interval was accepted.' }
[pscustomobject]@{Version=$taskVersion; CheckExitCode=$taskCheckCode; Output=$taskOutput; InvalidIntervalRejected=$true} | ConvertTo-Json
