#!/usr/bin/env bash
# 一条命令从源码产出可安装的 exe。Linux / macOS 与 CI 用这个；Windows 用 tools\build-installer.ps1。
#
#   ./tools/build-installer.sh
#
# 需要：.NET 8 SDK、makensis（Debian/Ubuntu: apt-get install nsis）、curl、unzip、sha256sum。
# 产物：out/ClipHatch-<版本>-win-x64-setup.exe
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

DOTNET="${DOTNET:-dotnet}"
TS_VERSION="1.104.7"
DEPS_URL="${DEPS_URL:-https://github.com/xejohv/cliphatch/releases/download/deps-${TS_VERSION}/tailscale-${TS_VERSION}-win-x64.zip}"
DEPS_SHA256="33b5e96a092b2d7edb9514ae9528f6e4117836d5880f3c18d72266b5158866e4"

need() { command -v "$1" >/dev/null 2>&1 || { echo "缺少 $1" >&2; exit 1; }; }
need "$DOTNET"; need makensis; need curl; need unzip; need sha256sum

echo "== 1/4 publish 主程序"
rm -rf stage/ClipHatch
"$DOTNET" publish ClipHatch.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:EnableWindowsTargeting=true -o stage/ClipHatch

echo "== 2/4 Tailscale ${TS_VERSION} 二进制"
if [ ! -f stage/Tailscale/tailscaled.exe ]; then
  mkdir -p stage/Tailscale
  echo "   下载 $DEPS_URL"
  curl -fL --retry 3 -o /tmp/cliphatch-deps.zip "$DEPS_URL"
  echo "$DEPS_SHA256  /tmp/cliphatch-deps.zip" | sha256sum -c -
  unzip -oq /tmp/cliphatch-deps.zip -d stage/Tailscale
fi

# 逐文件校验：手头这份二进制是不是构建时固定下来的那一份
while read -r hash name; do
  [ -n "$hash" ] || continue
  actual="$(sha256sum "stage/Tailscale/$name" | cut -d' ' -f1)"
  if [ "$actual" != "$hash" ]; then
    echo "哈希不符：stage/Tailscale/$name" >&2
    echo "  期望 $hash" >&2
    echo "  实际 $actual" >&2
    exit 1
  fi
done <<'HASHES'
c2382efe345c13d6e1592d6191118c7ecf7abf8a178d071459926e4094492991 tailscaled.exe
e10279fa2f34996b93525484f14984e8a1afa5ccf713d234f7db9aa33873b007 tailscale.exe
e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce wintun.dll
183adac21e7d96c508c8fd34d394b7b6708bc81564ad1bad61ab66143a008cd2 wintun-LICENSE.txt
a7ca6186a7963a0a60740f6047760eecd7a0234e8c38bd7e1e0bbcb324bda45b Tailscale-LICENSE.txt
HASHES

echo "== 3/4 安装器图标"
cp Assets/cliphatch.ico stage/icon.ico

echo "== 4/4 NSIS 打包"
mkdir -p out
makensis installer/cliphatch.nsi

echo
echo "完成："
ls -l out/*win-x64-setup.exe
sha256sum out/*win-x64-setup.exe
