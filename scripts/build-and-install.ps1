# AgentShareBridge 一键构建 + 签名 + 安装
# 用法（管理员 PowerShell）：
#   pwsh -ExecutionPolicy Bypass -File scripts\build-and-install.ps1
# 可选参数：
#   -SkipInstall     只构建出 msix，不安装
#   -PfxPassword     pfx 口令；不传则每次构建随机生成（pfx 随证书每次重新导出，
#                    口令只在单次构建内有效，无需记忆）
#   -NugetPackages   自定义 NuGet 缓存目录（默认不改，用 dotnet 全局缓存）
[CmdletBinding()]
param(
    [switch]$SkipInstall,
    [string]$PfxPassword,
    [string]$NugetPackages
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path $PSScriptRoot -Parent
$Csproj      = Join-Path $ProjectRoot "AgentShareBridge\AgentShareBridge.csproj"
$BuildDir    = Join-Path $ProjectRoot "build"
$PkgDir      = Join-Path $BuildDir "AppxPackages"
$PfxPath     = Join-Path $BuildDir "AgentShareBridge.pfx"
$CertSubject = "CN=AgentShareBridge"

New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null

if (-not $PfxPassword) {
    # pfx 每次构建从证书重新导出，随机口令即可，避免把固定口令写进脚本
    $PfxPassword = [Guid]::NewGuid().ToString("N")
}

if ($NugetPackages) {
    $env:NUGET_PACKAGES = $NugetPackages
    Write-Host "NUGET_PACKAGES => $env:NUGET_PACKAGES"
}

# ---------- 1. 自签名证书（不存在则创建） ----------
$cert = Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq $CertSubject } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    Write-Host "[1/4] 创建自签名证书 $CertSubject"
    $cert = New-SelfSignedCertificate -Type Custom -Subject $CertSubject `
        -KeyUsage DigitalSignature -FriendlyName "AgentShareBridge Dev" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
} else {
    Write-Host "[1/4] 复用已有证书 (Thumbprint: $($cert.Thumbprint))"
}

# 导出 pfx 供 MSBuild 签名
$secure = ConvertTo-SecureString $PfxPassword -AsPlainText -Force
Export-PfxCertificate -Cert $cert -FilePath $PfxPath -Password $secure -Force | Out-Null

# ---------- 2. 信任证书（需要管理员，否则旁加载会被拒） ----------
$trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople |
    Where-Object { $_.Thumbprint -eq $cert.Thumbprint } |
    Select-Object -First 1

if (-not $trusted) {
    $isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()
        ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        throw "需要管理员权限把证书加入『受信任人』。请用管理员 PowerShell 重跑本脚本。"
    }
    Write-Host "[2/4] 导入证书到 LocalMachine\TrustedPeople"
    $cerPath = Join-Path $BuildDir "AgentShareBridge.cer"
    Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null
    Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
} else {
    Write-Host "[2/4] 证书已被信任"
}

# ---------- 3. dotnet publish 出 MSIX ----------
Write-Host "[3/4] dotnet publish (win-x64, 自包含, MSIX)"
& dotnet publish $Csproj -c Release -r win-x64 --self-contained true `
    -p:Platform=x64 `
    -p:AppxPackageDir="$PkgDir\" `
    -p:UapAppxPackageBuildMode=Sideloading `
    -p:GenerateAppxPackageOnBuild=true `
    -p:AppxPackageSigningEnabled=true `
    -p:PackageCertificateKeyFile="$PfxPath" `
    -p:PackageCertificatePassword="$PfxPassword"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 (exit $LASTEXITCODE)" }

$msix = Get-ChildItem -Path $PkgDir -Filter *.msix -Recurse |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msix) { throw "未找到生成的 .msix" }
Write-Host "    产物: $($msix.FullName)"

if ($SkipInstall) { Write-Host "已跳过安装 (-SkipInstall)"; exit 0 }

# ---------- 4. 安装 / 覆盖安装 ----------
Write-Host "[4/4] 安装 MSIX"
$old = Get-AppxPackage -Name AgentShareBridge -ErrorAction SilentlyContinue
if ($old) { Remove-AppxPackage -Package $old.PackageFullName }
Add-AppxPackage -Path $msix.FullName -ForceUpdateFromAnyVersion

Write-Host ""
Write-Host "完成。验证方式：" -ForegroundColor Green
Write-Host "  1. 资源管理器右键任意文件 → 分享 → 应能看到「转发到 AI Agent」"
Write-Host "  2. 微信电脑版多选聊天记录 → 转发 → 转发到其他应用 → 选择本应用"
Write-Host "卸载：Get-AppxPackage -Name AgentShareBridge | Remove-AppxPackage"
