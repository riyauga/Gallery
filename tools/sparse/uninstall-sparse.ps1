# 卸载稀疏包（Gallery 卸载时调用）。证书保留：删除根证书会影响用户信任区且可能被其他用途引用。
# 用法：powershell -File tools\sparse\uninstall-sparse.ps1
param([string]$PackageName = 'Gallery')

$ErrorActionPreference = 'Stop'
$pkg = Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue
if ($pkg) {
  $pkg | Remove-AppxPackage -ErrorAction Stop
  Write-Output "稀疏包已卸载：$($pkg.PackageFullName)"
} else {
  Write-Output '稀疏包未安装，跳过'
}
