# 用户态签名+安装试验：证书放 CurrentUser\TrustedPeople（不需要管理员）
# 用法：
#   pwsh -ExecutionPolicy Bypass -File scripts\sign-and-install-user.ps1 [-MsixPath <路径>]
# 不传 -MsixPath 时自动取 build\AppxPackages 下最新的 .msix
[CmdletBinding()]
param(
    [string]$MsixPath
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path $PSScriptRoot -Parent
$buildDir    = Join-Path $ProjectRoot "build"

if (-not $MsixPath) {
    $msix = Get-ChildItem -Path (Join-Path $buildDir "AppxPackages") -Filter *.msix -Recurse |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $msix) { throw "未找到 .msix，请先运行 build-and-install.ps1 或传 -MsixPath" }
    $MsixPath = $msix.FullName
}

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
$pfx = Join-Path $buildDir "AgentShareBridge.pfx"
# pfx 每次从证书重新导出，随机口令即可
$pfxPassword = [Guid]::NewGuid().ToString("N")
$pw = ConvertTo-SecureString $pfxPassword -AsPlainText -Force

$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object Subject -eq 'CN=AgentShareBridge' | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=AgentShareBridge' `
        -KeyUsage DigitalSignature -FriendlyName 'AgentShareBridge Dev' `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
    Write-Host "证书已创建: $($cert.Thumbprint)"
} else { Write-Host "复用证书: $($cert.Thumbprint)" }

Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $pw -Force | Out-Null

$signtool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { throw "未找到 signtool.exe，请安装 Windows SDK" }
& $signtool.FullName sign /fd SHA256 /a /f $pfx /p $pfxPassword $MsixPath
if ($LASTEXITCODE -ne 0) { throw "签名失败" }

# 导入用户态 TrustedPeople
$cer = Join-Path $buildDir "AgentShareBridge.cer"
Export-Certificate -Cert $cert -FilePath $cer -Force | Out-Null
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\CurrentUser\TrustedPeople | Out-Null
Write-Host "证书已导入 CurrentUser\TrustedPeople"

# 安装
$old = Get-AppxPackage -Name AgentShareBridge -ErrorAction SilentlyContinue
if ($old) { Remove-AppxPackage -Package $old.PackageFullName }
Add-AppxPackage -Path $MsixPath -ForceUpdateFromAnyVersion
Write-Host "安装成功"
Get-AppxPackage -Name AgentShareBridge | Select-Object Name, Version, InstallLocation
