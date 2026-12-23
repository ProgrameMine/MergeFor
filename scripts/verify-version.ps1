<#
.SYNOPSIS
    校验版本号三处一致，且不低于指定基线。

.DESCRIPTION
    VSIX 安装器比对 Identity/@Version 决定是否覆盖已安装版本。
    版本号未递增时安装会被静默跳过，用户装到的仍是旧版。
    本脚本在构建前/后检查，避免发布时漏改。

.PARAMETER MinimumVersion
    期望的最低版本（如 1.3.1）。低于此值则失败。

.EXAMPLE
    pwsh scripts/verify-version.ps1 -MinimumVersion 1.3.1
#>
param(
    [Parameter(Mandatory = $false)]
    [string]$MinimumVersion
)

# 统一以 UTF-8 读取文件：Windows PowerShell 5.1 默认按 ANSI 读取无 BOM 的 UTF-8，
# 会把清单里的中文描述读成乱码，进而导致 XML 解析失败。
$ErrorActionPreference = 'Stop'
$Utf8 = New-Object System.Text.UTF8Encoding($false)
function Read-Text([string]$path) {
    return [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
}

$root = Split-Path $PSScriptRoot -Parent
$failed = $false

function Fail($msg) {
    Write-Host "  FAIL  $msg" -ForegroundColor Red
    $script:failed = $true
}

function Pass($msg) {
    Write-Host "  PASS  $msg" -ForegroundColor Green
}

# 1) csproj 中的版本三兄弟
$csproj = Join-Path $root 'MergeFor.csproj'
$xml = [xml](Read-Text $csproj)
$version = $xml.Project.PropertyGroup.Version
$assembly = $xml.Project.PropertyGroup.AssemblyVersion
$fileVer = $xml.Project.PropertyGroup.FileVersion

Write-Host "csproj:"
Write-Host "  Version          = $version"
Write-Host "  AssemblyVersion  = $assembly"
Write-Host "  FileVersion      = $fileVer"

if ($assembly -ne "$version.0") {
    Fail "AssemblyVersion ($assembly) 应为 $version.0"
} else {
    Pass "AssemblyVersion 与 Version 对应"
}

if ($fileVer -ne "$version.0") {
    Fail "FileVersion ($fileVer) 应为 $version.0"
} else {
    Pass "FileVersion 与 Version 对应"
}

# 2) 源清单版本
$manifest = Join-Path $root 'source.extension.vsixmanifest'
$mx = [xml](Read-Text $manifest)
$ns = New-Object System.Xml.XmlNamespaceManager($mx.NameTable)
$ns.AddNamespace('v', 'http://schemas.microsoft.com/developer/vsx-schema/2011')
$manifestVersion = $mx.SelectSingleNode('//v:Identity', $ns).Version

Write-Host "source.extension.vsixmanifest:"
Write-Host "  Identity/@Version = $manifestVersion"

if ($manifestVersion -ne $version) {
    Fail "源清单版本 ($manifestVersion) 与 csproj Version ($version) 不一致"
} else {
    Pass "源清单版本与 csproj 一致"
}

# 3) 若已构建，校验产物清单（真实生效的版本）
$built = Join-Path $root 'bin\Debug\net8.0-windows8.0\extension.vsixmanifest'
if (Test-Path $built) {
    $bx = [xml](Read-Text $built)
    $builtVersion = $bx.PackageManifest.Metadata.Identity.Version
    Write-Host "构建产物:"
    Write-Host "  Identity/@Version = $builtVersion"

    if ($builtVersion -ne "$version.0") {
        Fail "产物版本 ($builtVersion) 应为 $version.0 —— 请执行 dotnet build -t:Rebuild"
        Write-Host "        提示：仅修改 csproj 版本号时，增量构建可能不会重新打包 vsix，" -ForegroundColor Yellow
        Write-Host "              导致产物仍带旧版本号而安装时被跳过。" -ForegroundColor Yellow
    } else {
        Pass "产物版本已同步（安装器会识别为更新）"
    }
} else {
    Write-Host "（尚未构建，跳过产物校验）" -ForegroundColor Yellow
}

# 4) 与基线比较
if ($MinimumVersion) {
    $cur = [version]$version
    $min = [version]$MinimumVersion
    if ($cur -lt $min) {
        Fail "当前版本 $version 低于要求的 $MinimumVersion"
    } else {
        Pass "版本 $version >= 基线 $MinimumVersion"
    }
}

Write-Host ''
if ($failed) {
    Write-Host '版本校验失败：请按 AGENTS.md 更新三处版本号后重试。' -ForegroundColor Red
    exit 1
}

Write-Host '版本校验通过。' -ForegroundColor Green
exit 0
