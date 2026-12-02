# Read-only M0 baseline. Does not scan, request elevation, or change networking.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
$wireless = @(Get-NetAdapter -IncludeHidden | Where-Object { $_.HardwareInterface -and [int]$_.NdisPhysicalMedium -eq 9 })
[pscustomobject]@{
    CapturedUtc = [DateTime]::UtcNow.ToString('o')
    Windows = $os.Caption
    Version = $os.Version
    Elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    WlanService = [string](Get-Service WlanSvc).Status
    Adapters = @($wireless | ForEach-Object { [pscustomobject]@{
        InterfaceGuid = [string]$_.InterfaceGuid
        Name = $_.Name
        Description = $_.InterfaceDescription
        DriverVersion = $_.DriverVersion
        Enabled = ([int]$_.AdminStatus -eq 1)
    } })
} | ConvertTo-Json -Depth 4
