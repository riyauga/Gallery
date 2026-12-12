# 安装稀疏包：给 Gallery.exe 授予包身份（锁屏设置等 API 需要）。
# 由安装器/更新助手调用。幂等：版本相同则跳过，更新时原位注册。
# 用法：powershell -File tools\sparse\install-sparse.ps1 -Msix <msix> -Cer <cer> -ExternalDir <exe所在目录>
param(
  [Parameter(Mandatory=$true)][string]$Msix,
  [Parameter(Mandatory=$true)][string]$Cer,
  [Parameter(Mandatory=$true)][string]$ExternalDir,
  [string]$PackageName = 'Gallery'
)

$ErrorActionPreference = 'Stop'
foreach ($f in @($Msix,$Cer)) { if (-not (Test-Path $f)) { throw "缺少文件：$f" } }
if (-not (Test-Path (Join-Path $ExternalDir 'Gallery.exe'))) { throw "ExternalDir 下没有 Gallery.exe：$ExternalDir" }

# 只信任本版代码签名证书，不授予根 CA 信任。仅导入证书需要管理员权限。
$Cer = (Resolve-Path -LiteralPath $Cer).Path
$handle = [IO.File]::OpenRead($Cer)
try {
    if ((Get-FileHash -InputStream $handle -Algorithm SHA256).Hash -ne 'a468e60d95c1a7354cf69ee7dace4d8ed7bffdfbd7c315276e597b3509eb0513') {
        throw 'Gallery signing certificate mismatch'
    }
    $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($Cer)
    if (-not (Test-Path "Cert:\LocalMachine\TrustedPeople\$($cert.Thumbprint)")) {
        $import = Start-Process -FilePath "$env:SystemRoot\System32\certutil.exe" -Verb RunAs -WindowStyle Hidden -Wait -PassThru -ArgumentList ('-addstore TrustedPeople "{0}"' -f $Cer)
        if ($import.ExitCode -ne 0) { throw 'Gallery certificate import failed' }
    }
}
finally { $handle.Dispose() }

# 2) 读取目标包版本（随包落盘的 sparse-version.txt）
$pkgFull = (Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue)
$versionFile = Join-Path (Split-Path $Msix -Parent) 'sparse-version.txt'
if (-not (Test-Path $versionFile)) { throw "缺少版本文件：$versionFile" }
$verText = (Get-Content $versionFile -Raw).Trim()
$targetVer = [version]$verText

# 3) 已装同版本 → 跳过；不同版本 → 原位更新
if ($pkgFull) {
  $curVer = [version]([string]$pkgFull.Version)
  if ($curVer -eq $targetVer) { Write-Output "稀疏包已为版本 $targetVer，跳过"; exit 0 }
}

# 4) 注册（外部位置）
Add-AppxPackage -Path (Resolve-Path -LiteralPath $Msix).Path -ExternalLocation (Resolve-Path -LiteralPath $ExternalDir).Path -ErrorAction Stop
Write-Output "稀疏包已注册：版本 $targetVer，位置 $ExternalDir"
