# Screenception - uninstall virtual display driver (admin)
param(
    [string]$BasePath = $PSScriptRoot,
    [string]$LogPath = $null
)

$ErrorActionPreference = 'Continue'
if ([string]::IsNullOrWhiteSpace($LogPath)) { $LogPath = Join-Path $BasePath 'uninstall.log' }
try { Start-Transcript -Path $LogPath -Force | Out-Null } catch { }

$nef = Join-Path $BasePath 'nefconc.exe'
$classGuid = '{4D36E968-E325-11CE-BFC1-08002BE10318}'

Write-Output "=== uninstall begin $(Get-Date -Format o) ==="
if (Test-Path $nef) {
    & $nef --remove-device-node --hardware-id 'Root\MttVDD' --class-guid $classGuid 2>&1 | ForEach-Object { "nefconc: $_" }
    & $nef --remove-driver-store-package --inf-name 'MttVDD.inf' 2>&1 | ForEach-Object { "nefconc: $_" }
}
Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
    Format-Table Status, FriendlyName, InstanceId -AutoSize | Out-String | Write-Output
Write-Output "=== uninstall end $(Get-Date -Format o) ==="
Stop-Transcript | Out-Null
