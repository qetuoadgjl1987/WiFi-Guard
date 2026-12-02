[CmdletBinding()]
param([string]$Dotnet = 'dotnet', [switch]$SkipPublish)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $taskRoot
try {
    & $Dotnet test WiFiGuard.slnx -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    & $Dotnet build WiFiGuard.slnx -c Release --nologo --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if (!$SkipPublish) {
        $taskOutput = Join-Path $taskRoot 'artifacts/WiFiGuard-desktop-win-x64'
        & $Dotnet publish src/WiFiGuard.Desktop/WiFiGuard.Desktop.csproj -c Release -r win-x64 --self-contained true -o $taskOutput --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
        Copy-Item -LiteralPath (Join-Path $taskRoot 'README.md') -Destination $taskOutput
        Copy-Item -LiteralPath (Join-Path $taskRoot '解决办法.md') -Destination $taskOutput
        $taskDocs = Join-Path $taskOutput 'docs'
        New-Item -ItemType Directory -Force -Path $taskDocs | Out-Null
        foreach ($taskDoc in @('技术方案.md','测试验收计划.md','实施验证记录.md','人工验收步骤.md')) {
            Copy-Item -LiteralPath (Join-Path $taskRoot ('docs/' + $taskDoc)) -Destination $taskDocs
        }
        [ordered]@{ version='0.3.1'; builtUtc=[DateTime]::UtcNow.ToString('o'); sourceCommit=(& git rev-parse HEAD);
            sourceDirty=([bool](& git status --porcelain)); runtime='win-x64'; selfContained=$true } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $taskOutput 'build-info.json') -Encoding UTF8
        $taskZip = Join-Path $taskRoot 'artifacts/WiFiGuard-0.3.1-win-x64.zip'
        Compress-Archive -LiteralPath $taskOutput -DestinationPath $taskZip -Force
        Get-FileHash -LiteralPath $taskZip -Algorithm SHA256 | Format-List
    }
} finally { Pop-Location }
