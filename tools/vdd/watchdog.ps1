param([int]$ParentPid, [string]$ScriptDir)
$ErrorActionPreference = 'SilentlyContinue'
while (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) { Start-Sleep -Seconds 2 }
Start-Sleep -Milliseconds 500
$toggle = Join-Path $ScriptDir 'virtual-screen-toggle.ps1'
if (Test-Path $toggle) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File $toggle release | Out-Null
}
