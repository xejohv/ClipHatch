# ClipHatch 一条命令构建安装包（Windows 本机）
#   pwsh -File tools\build-installer.ps1
# 需要：.NET 8 SDK、NSIS（makensis 在 PATH 里）、PowerShell 7。
# 产物：out\ClipHatch-<版本>-win-x64-setup.exe

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

$TsVersion = '1.104.7'
$DepsUrl = "https://github.com/xejohv/cliphatch/releases/download/deps-$TsVersion/tailscale-$TsVersion-win-x64.zip"
$DepsSha256 = '33b5e96a092b2d7edb9514ae9528f6e4117836d5880f3c18d72266b5158866e4'

$hashes = @{
  'tailscaled.exe'       = 'c2382efe345c13d6e1592d6191118c7ecf7abf8a178d071459926e4094492991'
  'tailscale.exe'        = 'e10279fa2f34996b93525484f14984e8a1afa5ccf713d234f7db9aa33873b007'
  'wintun.dll'           = 'e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce'
  'wintun-LICENSE.txt'   = '183adac21e7d96c508c8fd34d394b7b6708bc81564ad1bad61ab66143a008cd2'
  'Tailscale-LICENSE.txt'= 'a7ca6186a7963a0a60740f6047760eecd7a0234e8c38bd7e1e0bbcb324bda45b'
}

Write-Host '== 1/4 publish 主程序'
Remove-Item -Recurse -Force 'stage\ClipHatch' -ErrorAction SilentlyContinue
dotnet publish ClipHatch.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:EnableWindowsTargeting=true -o stage\ClipHatch
if ($LASTEXITCODE -ne 0) { throw 'publish 失败' }

Write-Host "== 2/4 Tailscale $TsVersion 二进制"
if (-not (Test-Path 'stage\Tailscale\tailscaled.exe')) {
  New-Item -ItemType Directory -Force 'stage\Tailscale' | Out-Null
  $zip = Join-Path $env:TEMP "cliphatch-deps-$TsVersion.zip"
  Invoke-WebRequest -Uri $DepsUrl -OutFile $zip -UseBasicParsing
  $actual = (Get-FileHash -Algorithm SHA256 $zip).Hash.ToLower()
  if ($actual -ne $DepsSha256) { throw "依赖包哈希不符：$actual" }
  Expand-Archive -Path $zip -DestinationPath 'stage\Tailscale' -Force
}

foreach ($name in $hashes.Keys) {
  $actual = (Get-FileHash -Algorithm SHA256 "stage\Tailscale\$name").Hash.ToLower()
  if ($actual -ne $hashes[$name]) { throw "哈希不符：stage\Tailscale\$name" }
}
Write-Host '   5 个文件校验通过'

Write-Host '== 3/4 安装器图标'
Copy-Item 'Assets\cliphatch.ico' 'stage\icon.ico' -Force

Write-Host '== 4/4 NSIS 打包'
New-Item -ItemType Directory -Force 'out' | Out-Null
makensis installer\cliphatch.nsi
if ($LASTEXITCODE -ne 0) { throw 'makensis 失败' }

Write-Host ''
Write-Host '完成：'
Get-ChildItem 'out\*win-x64-setup.exe' | Format-Table Name, Length
Get-ChildItem 'out\*win-x64-setup.exe' | ForEach-Object { (Get-FileHash -Algorithm SHA256 $_.FullName).Hash }
