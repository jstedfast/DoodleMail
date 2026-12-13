# SPDX-License-Identifier: GPL-3.0-only
# Development shell for NixOS: the .NET SDK plus the native libraries that Avalonia
# and the native WebKitGTK adapter load at run time.
{ pkgs ? import <nixpkgs> { } }:

let
  runtimeLibs = with pkgs; [
    # Avalonia (Wayland and X11 backends, Skia, HarfBuzz) and fonts
    fontconfig freetype libGL libICE libSM libx11 libxcursor libxext libxi libxrandr
    libxrender libxtst libxkbcommon wayland
    # Native web view
    gtk3 webkitgtk_4_1 libsoup_3 glib
    # Credential storage and desktop notifications
    libsecret libnotify
  ];
in
pkgs.mkShell {
  packages = [ pkgs.libnotify ];
  LD_LIBRARY_PATH = pkgs.lib.makeLibraryPath runtimeLibs;
}
