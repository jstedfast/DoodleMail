# SPDX-License-Identifier: GPL-3.0-only
# Ship the published Native AOT executable and its private libraries unchanged.
%global debug_package %{nil}
%global __os_install_post %{nil}
%global _build_id_links none

Name:           doodlemail
Version:        %{app_version}
Release:        1
Summary:        Doodle Mail desktop email client (nightly build)
License:        GPL-3.0-only
URL:            https://github.com/jstedfast/DoodleMail
ExclusiveArch:  x86_64
AutoProv:       no

# The runtime and UI load these libraries dynamically, outside the ELF dependency scan.
Requires:       ca-certificates, libgcc, libstdc++, libicu, openssl-libs, krb5-libs, libz.so.1()(64bit)
Requires:       gtk3, webkit2gtk4.1, libsoup3, libsecret, libnotify, fontconfig, freetype
Requires:       libGL.so.1()(64bit), libwayland-client, libxkbcommon
Requires:       libICE, libSM, libX11, libXcursor, libXext, libXi, libXrandr, libXrender, libXtst

%description
Doodle Mail is a desktop email client for IMAP, POP3 and local mail.
This self-contained nightly build does not require a separate .NET installation.

%install
sh "%{packaging_dir}/stage-app.sh" "%{buildroot}"

%files
/opt/doodlemail
%{_bindir}/doodlemail
%{_datadir}/applications/doodlemail.desktop
%{_datadir}/icons/hicolor/*/apps/doodlemail.png
%{_datadir}/icons/hicolor/scalable/apps/doodlemail.svg
