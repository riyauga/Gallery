# 构建稀疏包：只给 Gallery.exe 授予包身份（用于 TrySetLockScreenImageAsync 等需要包身份的 API）。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tools\sparse\build-sparse.ps1 -SdkBin "D:\Tools\WinSDK\bin\10.0.26100.0\x64" -OutDir "<发布目录>"
# 版本取自仓库根 Gallery.Version.props，与程序版本一致。
param(
  [Parameter(Mandatory=$true)][string]$SdkBin,
  [Parameter(Mandatory=$true)][string]$OutDir,
  [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
$sparseDir = Join-Path $PSScriptRoot '.work'
$manifestTpl = Join-Path $PSScriptRoot 'AppxManifest.xml'
$cer = Join-Path $PSScriptRoot 'gallery.cer'
$signer = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cer)
if (-not (Test-Path "Cert:\CurrentUser\My\$($signer.Thumbprint)")) { throw '缺少 Gallery 签名证书' }
# 与托盘图标同源：Gallery.ico 的 256x256 PNG（黑底白山峰），保证任务栏/开始菜单
# 与托盘是同一图形、等比例放大不被裁剪。不要用 extension/icons/icon128.png（透明底细黑线，是另一套图）。
$icon = Join-Path $PSScriptRoot 'gallery-logo.png'

$makeappx = Join-Path $SdkBin 'makeappx.exe'
$makepri = Join-Path $SdkBin 'makepri.exe'
$signtool = Join-Path $SdkBin 'signtool.exe'
foreach ($f in @($makeappx,$makepri,$signtool,$manifestTpl,$cer,$icon)) {
  if (-not (Test-Path $f)) { throw "缺少文件：$f" }
}

# 读版本
$verProps = Get-Content (Join-Path $RepoRoot 'Gallery.Version.props') -Raw
if ($verProps -notmatch '<Version>\s*([0-9]+\.[0-9]+\.[0-9]+)\s*</Version>') { throw '无法解析版本' }
# 第四位为稀疏包修订号，图标资源更新需要高于已注册的 .0。
$version = $Matches[1] + '.4'

# 准备临时打包目录
if (Test-Path $sparseDir) { Remove-Item $sparseDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $sparseDir | Out-Null
(Get-Content $manifestTpl -Raw).Replace('__VERSION__', $version) | Set-Content (Join-Path $sparseDir 'AppxManifest.xml') -Encoding UTF8
# 清单路径与包内资源、外部位置保持一致。任务栏需要无底板的目标尺寸资源。
$logos = Join-Path $sparseDir 'sparse-runtime'
New-Item -ItemType Directory -Force -Path $logos | Out-Null
Copy-Item $icon (Join-Path $logos 'sparse-logo.png')
# 从桌面 ICO 的各个 PNG 帧取出原始图标，保留圆角 Alpha。
$ico = [IO.File]::ReadAllBytes((Join-Path $RepoRoot 'assets\Gallery.ico'))
for ($i = 0; $i -lt [BitConverter]::ToUInt16($ico,4); $i++) {
  $entry = 6 + 16 * $i
  $size = [int]$ico[$entry]
  if (!$size) { $size = 256 }
  $length = [BitConverter]::ToInt32($ico,$entry+8)
  $offset = [BitConverter]::ToInt32($ico,$entry+12)
  $png = [byte[]]$ico[$offset..($offset+$length-1)]
  foreach ($suffix in @('','_altform-unplated','_altform-lightunplated')) {
    [IO.File]::WriteAllBytes((Join-Path $logos "GalleryIcon.targetsize-$size$suffix.png"),$png)
  }
}
Copy-Item $icon (Join-Path $logos 'GalleryIcon.png')
$config = Join-Path $PSScriptRoot '.work-priconfig.xml'
& $makepri createconfig /cf $config /dq zh-CN /o
if ($LASTEXITCODE -ne 0) { throw "makepri createconfig 失败：$LASTEXITCODE" }
# 外部目录的 resources.pri 同时供 Shell 与 WinUI 读取，必须合并主程序资源。
Copy-Item (Join-Path (Split-Path $OutDir -Parent) 'Gallery.pri') $sparseDir
& $makepri new /pr $sparseDir /cf $config /of (Join-Path $sparseDir 'resources.pri') /o
if ($LASTEXITCODE -ne 0) { throw "makepri new 失败：$LASTEXITCODE" }
Remove-Item -LiteralPath (Join-Path $sparseDir 'Gallery.pri')
Remove-Item -LiteralPath $config
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Get-ChildItem -LiteralPath $logos -File | Copy-Item -Destination $OutDir -Force
Copy-Item (Join-Path $sparseDir 'resources.pri') (Join-Path (Split-Path $OutDir -Parent) 'resources.pri') -Force
# 固定文件名，便于安装器/更新助手按名调用；版本在包 Identity 内标识。
$msixName = "Gallery-sparse.msix"
$msix = Join-Path $OutDir $msixName
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# 打包（/nv 跳过对外部 exe 的路径校验）
& $makeappx pack /o /d $sparseDir /nv /p $msix
if ($LASTEXITCODE -ne 0) { throw "makeappx 失败：$LASTEXITCODE" }

# 签名
& $signtool sign /fd SHA256 /s My /sha1 $signer.Thumbprint $msix
if ($LASTEXITCODE -ne 0) { throw "signtool 签名失败：$LASTEXITCODE" }

# 版本号随包落盘，供安装脚本判断是否需要重注册（文件名固定，不含版本）。
Set-Content -LiteralPath (Join-Path $OutDir 'sparse-version.txt') -Value $version -Encoding ascii -NoNewline

Write-Output "稀疏包已生成：$msix"
Write-Output "证书公钥：$cer"
