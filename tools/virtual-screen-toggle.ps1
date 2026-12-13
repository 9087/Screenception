param([ValidateSet('release','attach')][string]$Action = 'release')
$ErrorActionPreference = 'Continue'
$dev = Get-PnpDevice -Class Display | Where-Object { $_.FriendlyName -like '*Virtual Display Driver*' } | Select-Object -First 1
if (-not $dev) { Write-Output '未找到 Virtual Display Driver'; exit 1 }
if ($Action -eq 'release') {
    Write-Output "禁用虚拟显示适配器: $($dev.InstanceId)"
    & pnputil /disable-device $dev.InstanceId
} else {
    Write-Output "启用虚拟显示适配器: $($dev.InstanceId)"
    & pnputil /enable-device $dev.InstanceId
}
