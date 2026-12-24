#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-only
set -eu

here=$(cd "$(dirname "$0")" && pwd)
artifacts="$here/../../artifacts"
publish="$artifacts/linux-x64"
version=$(sed 's/-nightly\./~nightly./' "$publish/VERSION")
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT

app="$stage/opt/doodlemail"
mkdir -p "$app" "$stage/usr/bin" "$stage/DEBIAN"
cp -R "$publish/." "$app/"
find "$stage" -type d -exec chmod 755 {} +
find "$app" -type f -exec chmod 644 {} +
chmod 755 "$app/DoodleMail.Desktop"
ln -s /opt/doodlemail/DoodleMail.Desktop "$stage/usr/bin/doodlemail"
DESTDIR="$stage" sh "$here/install-desktop-entry.sh" doodlemail
install -Dm644 "$app/licenses/DoodleMail.txt" "$stage/usr/share/doc/doodlemail/copyright"

cat > "$stage/DEBIAN/control" <<EOF
Package: doodlemail
Version: $version
Section: mail
Priority: optional
Architecture: amd64
Maintainer: Doodle Mail <jstedfast@users.noreply.github.com>
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libgssapi-krb5-2, libgtk-3-0t64 | libgtk-3-0, libwebkit2gtk-4.1-0, libsoup-3.0-0, libsecret-1-0, libnotify4, libfontconfig1, libfreetype6, libgl1, libice6, libsm6, libx11-6, libxcursor1, libxext6, libxi6, libxrandr2, libxrender1, libxtst6, libxkbcommon0, libwayland-client0
Description: Doodle Mail desktop email client (nightly build)
EOF

dpkg-deb --root-owner-group --build "$stage" "$artifacts/doodlemail-linux-amd64.deb"
