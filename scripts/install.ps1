# 构建 Release 并把生成的 .hutao 安装到胡桃工具箱的插件目录。
# 用法：powershell -ExecutionPolicy Bypass -File scripts\install.ps1 [-NoBuild]
param(
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'HutaoCloudAutoLogon.csproj'
$package = Join-Path $root 'bin\Release\HutaoCloudAutoLogon.hutao'
$pluginsDirectory = Join-Path $env:LOCALAPPDATA 'SnapHutaoRemastered\Plugins'
$enabledPackage = Join-Path $pluginsDirectory 'HutaoCloudAutoLogon.hutao'
$disabledPackage = Join-Path $pluginsDirectory 'HutaoCloudAutoLogon.hutaodisabled'

if (-not $NoBuild) {
    Write-Host '==> dotnet build -c Release'
    & dotnet build $project -c Release
    if ($LASTEXITCODE -ne 0) { throw "构建失败（退出码 $LASTEXITCODE）" }
}

if (-not (Test-Path -LiteralPath $package)) { throw "未找到插件包：$package" }
New-Item -ItemType Directory -Path $pluginsDirectory -Force | Out-Null

# 插件此前被禁用时保持禁用状态，否则装为启用。
if ((Test-Path -LiteralPath $disabledPackage) -and -not (Test-Path -LiteralPath $enabledPackage)) {
    Copy-Item -LiteralPath $package -Destination $disabledPackage -Force
    Write-Host "==> 已安装（保持禁用状态）：$disabledPackage"
} else {
    Copy-Item -LiteralPath $package -Destination $enabledPackage -Force
    Write-Host "==> 已安装：$enabledPackage"
}

Write-Host '==> 请重启胡桃工具箱，然后在「插件管理 → 胡桃云自动登录 → 设置」中填写账号与密码。'
