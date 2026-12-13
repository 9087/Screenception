# 清理残留/幽灵显示器（需要管理员）
# 用法: powershell -NoProfile -ExecutionPolicy Bypass -File cleanup-ghost-monitors.ps1
$ErrorActionPreference = 'Continue'
Write-Output '=== 当前显示器设备 ==='
Get-PnpDevice -Class Monitor | Format-Table Status, FriendlyName, InstanceId -AutoSize
$ghosts = Get-PnpDevice -Class Monitor -Status Unknown -ErrorAction SilentlyContinue
foreach ($g in $ghosts) {
    Write-Output "移除: $($g.FriendlyName) $($g.InstanceId)"
    try { & pnputil /remove-device $g.InstanceId } catch { Write-Output "失败: $($_.Exception.Message)" }
}
Write-Output '完成（如仍可见，重启后可彻底清理）'
