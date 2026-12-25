#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-only
set -eu

here=$(cd "$(dirname "$0")" && pwd)
stage=${1:?Expected an empty package root}
app="$stage/opt/doodlemail"
mkdir "$stage/opt" "$stage/usr"
mkdir "$app" "$stage/usr/bin"
cp -R "$here/../../artifacts/linux-x64/." "$app/"
chmod 755 "$stage" "$stage/opt" "$stage/usr" "$stage/usr/bin"
find "$app" -type d -exec chmod 755 {} +
find "$app" -type f -exec chmod 644 {} +
chmod 755 "$app/DoodleMail.Desktop"
ln -s /opt/doodlemail/DoodleMail.Desktop "$stage/usr/bin/doodlemail"
DESTDIR="$stage" sh "$here/install-desktop-entry.sh" doodlemail
