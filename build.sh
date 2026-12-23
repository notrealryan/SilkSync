#!/usr/bin/env bash
# Builds the Linux PC app: the art, then a self-contained SilkSync binary, then a release tarball in ./release
#
#   ./build.sh
#
# Needs the .NET 10 SDK (dotnet on PATH, ~/.dotnet/dotnet, or DOTNET=/path/to/dotnet) and libgdiplus for the art step.
# The Switch app and the Windows build use build.ps1.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
version="$(sed -n 's/^APP_VERSION[[:space:]]*:=[[:space:]]*\([^[:space:]]*\).*/\1/p' "$root/switch/Makefile" | head -n 1)"
[ -n "$version" ] || { echo "APP_VERSION not found in switch/Makefile" >&2; exit 1; }

dotnet="${DOTNET:-}"
if [ -z "$dotnet" ]; then
    if command -v dotnet >/dev/null 2>&1; then dotnet=dotnet
    elif [ -x "$HOME/.dotnet/dotnet" ]; then dotnet="$HOME/.dotnet/dotnet"
    else echo "The .NET 10 SDK was not found. Install it, or set DOTNET=/path/to/dotnet." >&2; exit 1; fi
fi
step() { printf '\033[36m== %s\033[0m\n' "$1"; }

step "Art (logo, icons, backgrounds, font sheets)"
"$dotnet" build "$root/art/make_art.Linux.csproj" -c Release -v quiet -nologo
# libgdiplus can't use fonts loaded from files, so make_art finds them by name through fontconfig.
# This config shows fontconfig only assets/fonts, so the art never picks up a system font.
fc="$(mktemp -d)"; trap 'rm -rf "$fc"' EXIT
fontdir="$(printf '%s' "$root/assets/fonts" | sed 's/&/\&amp;/g; s/</\&lt;/g; s/>/\&gt;/g')"
printf '<?xml version="1.0"?>\n<!DOCTYPE fontconfig SYSTEM "fonts.dtd">\n<fontconfig><dir>%s</dir><cachedir>%s</cachedir></fontconfig>\n' \
    "$fontdir" "$fc/cache" > "$fc/fonts.conf"
if ! FONTCONFIG_FILE="$fc/fonts.conf" "$dotnet" "$root/art/bin/Release/net10.0/make_art.dll" "$root"; then
    echo "make_art failed. It draws with System.Drawing, which needs libgdiplus. Install the libgdiplus package and run ./build.sh again." >&2
    exit 1
fi
cp "$root/art/areas.txt" "$root/switch/romfs/areas.txt"

step "PC app"
"$dotnet" publish "$root/pc/SilkSync.Linux.csproj" -c Release -nologo -o "$root/pc/publish"

step "Release tarball"
name="SilkSync-$version-linux-x64"
stage="$root/release/$name"
rm -rf "$stage"
mkdir -p "$stage"
cp "$root/pc/publish/SilkSync" "$stage/SilkSync"
chmod +x "$stage/SilkSync"
cp "$root/pc/logo.png" "$stage/silksync.png"
cp "$root/LICENSE" "$stage/LICENSE.txt"
cp "$root/THIRD-PARTY-NOTICES.md" "$stage/THIRD-PARTY-NOTICES.txt"
cp "$root/docs/QUICKSTART.txt" "$stage/README.txt"
# A menu entry for the install location in README.txt. Exec escaping follows the Desktop Entry spec.
cat > "$stage/silksync.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=SilkSync
Comment=Sync Hollow Knight: Silksong saves between this PC and a Switch
Exec=sh -c "exec \\"\\$HOME/.local/share/SilkSync/SilkSync\\""
Icon=silksync
Terminal=false
Categories=Game;
EOF
tar -czf "$root/release/$name.tar.gz" -C "$root/release" "$name"
printf '\033[32mRelease: %s\033[0m\n' "$root/release/$name.tar.gz"
