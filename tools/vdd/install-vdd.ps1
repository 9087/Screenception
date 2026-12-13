# Screenception - install virtual display driver (MttVDD, MIT, SignPath signed)
# Requires administrator (the app launches it elevated).
param(
    [string]$BasePath = $PSScriptRoot,
    [string]$LogPath = $null
)

$ErrorActionPreference = 'Continue'
if ([string]::IsNullOrWhiteSpace($LogPath)) { $LogPath = Join-Path $BasePath 'install.log' }
try { Start-Transcript -Path $LogPath -Force | Out-Null } catch { }

$pkg = Join-Path $BasePath 'pkg'
$nef = Join-Path $BasePath 'nefconc.exe'
$inf = Join-Path $pkg 'MttVDD.inf'
$classGuid = '{4D36E968-E325-11CE-BFC1-08002BE10318}'

Write-Output "=== install begin $(Get-Date -Format o) ==="
Write-Output "admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"
Write-Output "base=$BasePath"
Write-Output "nefconc: $(Test-Path $nef) | inf: $(Test-Path $inf) | cat: $(Test-Path (Join-Path $pkg 'MttVDD.cat'))"

# 1) config dir (C:\VirtualDisplayDriver needs admin)
New-Item -ItemType Directory -Force -Path 'C:\VirtualDisplayDriver' | Out-Null
Copy-Item (Join-Path $BasePath 'vdd_settings.xml') 'C:\VirtualDisplayDriver\vdd_settings.xml' -Force
Write-Output 'config copied'

# 2) stage driver package (may prompt for publisher confirmation)
& pnputil /add-driver $inf /install 2>&1 | ForEach-Object { "pnputil: $_" }
Start-Sleep -Milliseconds 800

# 3) create root device node + install
if (Test-Path $nef) {
    & $nef install $inf 'Root\MttVDD' --no-duplicates 2>&1 | ForEach-Object { "nefconc: $_" }
}
Start-Sleep -Seconds 2

Write-Output '=== display adapters ==='
Get-PnpDevice -Class Display -ErrorAction SilentlyContinue |
    Format-Table Status, FriendlyName, InstanceId -AutoSize | Out-String | Write-Output
Write-Output '=== monitors ==='
Get-PnpDevice -Class Monitor -ErrorAction SilentlyContinue |
    Format-Table Status, FriendlyName, InstanceId -AutoSize | Out-String | Write-Output
Write-Output "=== install end $(Get-Date -Format o) ==="
Stop-Transcript | Out-Null
