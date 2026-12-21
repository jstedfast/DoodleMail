#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-only
# Installs the Doodle Mail desktop entry and icons for the current user, so Wayland
# compositors (which take a window's icon from the desktop entry matching its app id,
# "doodlemail") and app launchers show the Doodle Mail icon.
#
# Usage: install-desktop-entry.sh [command]
#   command  What the launcher runs. Defaults to the Debug build in this repository,
#            started through shell.nix on NixOS so its native libraries are found.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
icons="$repo/src/DoodleMail.Desktop/Assets/Icons"
data=${XDG_DATA_HOME:-$HOME/.local/share}
if [ -n "${DESTDIR:-}" ]; then
	data="$DESTDIR/usr/share"
fi

if [ $# -gt 0 ]; then
	command=$*
else
	app="$repo/src/DoodleMail.Desktop/bin/Debug/net11.0/DoodleMail.Desktop"
	[ -x "$app" ] || { echo "Build the app first (dotnet build src/DoodleMail.Desktop) or pass the command to run." >&2; exit 1; }
	if [ -e /etc/NIXOS ]; then
		command="nix-shell \"$repo/shell.nix\" --run \"$app\""
	else
		command="\"$app\""
	fi
fi

for size in 16 24 32 48 64 256 512; do
	install -Dm644 "$icons/doodle-mail-$size.png" "$data/icons/hicolor/${size}x$size/apps/doodlemail.png"
done
install -Dm644 "$icons/doodle-mail.svg" "$data/icons/hicolor/scalable/apps/doodlemail.svg"

mkdir -p "$data/applications"
sed "s|^Exec=.*|Exec=$command|" "$here/doodlemail.desktop" > "$data/applications/doodlemail.desktop"

[ -z "${DESTDIR:-}" ] || exit 0
command -v update-desktop-database >/dev/null && update-desktop-database "$data/applications" || true
command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q "$data/icons/hicolor" || true
echo "Installed $data/applications/doodlemail.desktop (Exec=$command)"
