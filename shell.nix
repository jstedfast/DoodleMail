# SPDX-License-Identifier: GPL-3.0-only
# Development shell for NixOS: the .NET SDK plus the native libraries that Avalonia
# and the prebuilt Chromium Embedded Framework binaries load at run time.
{ pkgs ? import <nixpkgs> { } }:

let
  runtimeLibs = with pkgs; [
    # Avalonia (X11 backend, Skia, HarfBuzz) and fonts
    fontconfig freetype libGL libICE libSM xorg.libX11 xorg.libXcursor xorg.libXext xorg.libXi xorg.libXrandr
    xorg.libXrender xorg.libXtst libxkbcommon
    # Chromium Embedded Framework
    alsa-lib at-spi2-atk at-spi2-core atk cairo cups dbus expat glib gtk3 libdrm libgbm mesa nspr nss pango
    xorg.libxcb xorg.libXcomposite xorg.libXdamage libxfixes libxshmfence systemd
    # Credential storage and desktop notifications
    libsecret libnotify
  ];
in
pkgs.mkShell {
  packages = [ pkgs.libnotify ];
  LD_LIBRARY_PATH = pkgs.lib.makeLibraryPath runtimeLibs;
}
