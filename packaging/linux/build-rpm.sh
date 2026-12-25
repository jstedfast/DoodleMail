#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-only
set -eu

here=$(cd "$(dirname "$0")" && pwd)
artifacts="$here/../../artifacts"
package=doodlemail-linux-x86_64.rpm
version=$(sed 's/-nightly\./~nightly./' "$artifacts/linux-x64/VERSION")
build=$(mktemp -d)
trap 'rm -rf "$build"' EXIT

rpmbuild -bb --define "_topdir $build" --define "_rpmfilename $package" \
    --define "app_version $version" \
    --define "packaging_dir $here" "$here/doodlemail.spec"
mv "$build/RPMS/$package" "$artifacts/"
