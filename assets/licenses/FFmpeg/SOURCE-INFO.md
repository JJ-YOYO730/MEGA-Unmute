# Corresponding FFmpeg source and build

The included ffmpeg-9.0.2.tar.xz is the complete, unmodified official release archive. No patches or external codec libraries were used. The included cl-msvc.sh adapter normalizes only compiler-version banners on localized MSVC installations; all compilation arguments are forwarded unchanged. FFmpeg is built as a separate executable; the desktop app communicates with it through command-line arguments and WAV files.

The build-bundled-ffmpeg.ps1, build-native.sh and cl-msvc.sh build scripts supplied in this source kit are licensed under LGPL-2.1-or-later, with permission to modify and redistribute under those terms. See COPYING.LGPLv2.1. This grant applies to these build scripts and does not change the desktop application's license.

This configuration disables GPL, version3, nonfree, network protocols, hardware acceleration, capture devices and external-library autodetection. Native decoders/demuxers remain available subject to their built-in dependencies. Only the pcm_s16le encoder, WAV muxer and file protocol are enabled. The effective configuration and lists are included.

The original ffbuild/config.log is deliberately removed after the build because upstream configure dumps inherited shell/environment variables into it. CONFIGURE-RECORD.txt contains only the fixed build arguments and configure's normal standard-output summary, without reading or copying the raw environment dump. The generated config.h, config_components.h and config.mak are also included.

To rebuild on Windows x64, provide Visual Studio 2022 C++ Build Tools with a Windows SDK and Git for Windows. Run the included PowerShell script with -BuildRoot <directory>. It downloads only pinned official source/build-tool archives unless -Offline is supplied. The original source archive next to the script is reused. Offline builds additionally require the pinned make and zstd archives in <directory>/downloads. No system PATH or installed tools are modified; compiler environment changes exist only in the build subprocess. Source files are extracted unchanged, then built out of tree.

See COPYING.LGPLv2.1 and LICENSE.md for license terms. Build-tool archives are used only to compile/extract and are not linked into or distributed with ffmpeg.exe. The imported DLL list is included for checking the static C-runtime build.