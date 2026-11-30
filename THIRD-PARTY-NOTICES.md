# 第三方组件

Unmute 使用以下组件。完整许可文件随发布物放入 `licenses/`。

| 组件 | 用途 | 许可与来源 |
| --- | --- | --- |
| .NET / WPF | Windows 界面及运行库 | MIT；https://github.com/dotnet/runtime ，https://github.com/dotnet/wpf |
| Noto Sans SC | 网页与原生界面字体，Regular / SemiBold 常用字子集 | SIL OFL 1.1，见 `licenses/NotoSansSC-OFL.txt`；源字体来自 Google Fonts Noto Sans SC。 |
| Microsoft Edge WebView2 SDK 1.0.4191.47 | 应用内的本地 HTML 纪要阅读 | 随附 SDK 的许可与声明见 `licenses/WebView2-SDK-LICENSE.txt`、`licenses/WebView2-SDK-NOTICE.txt`。软件使用 Windows 上已有的 WebView2 Runtime。 |
| Microsoft.Windows.SDK.NET.Ref 10.0.17763.57 | WebView2 合成视图的 Windows Runtime 投影 | [Windows SDK 软件许可条款](https://aka.ms/WinSDKLicenseURL) |
| Microsoft.Data.Sqlite / SQLitePCLRaw | 本地任务和人物数据 | MIT / Apache-2.0；按 NuGet 包内许可归档 |
| NAudio 2.3.0 | Windows WASAPI 麦克风和回环录音 | MIT，见 `licenses/NAudio-LICENSE.txt`。[NAudio v2.3.0](https://github.com/naudio/NAudio/releases/tag/v2.3.0) |
| NAudio.Lame 2.1.0 | Windows MP3 编码包装 | MIT，见 `licenses/NAudio.Lame-LICENSE.txt`。[NAudio.Lame v2.1.0](https://github.com/Corey-M/NAudio.Lame/releases/tag/v2.1.0) |
| LAME 3.100 | 独立的 Windows x64 MP3 编码 DLL | LGPL，见 `licenses/LAME-LGPL.txt`。包内代码归档 `sources/lame/lame-3.100.tar.gz` 包含构建文件，DLL 和源码在 `components.json` 中固定校验值。[LAME 项目](https://lame.sourceforge.io/) |
| SQLite | 数据库引擎 | Public Domain；https://sqlite.org/copyright.html |
| sherpa-onnx 2.0.1 | 本地声音向量提取及人声活动检测 | Apache-2.0；https://github.com/k2-fsa/sherpa-onnx |
| Silero VAD ONNX | 转写前在本地检测人声活动 | MIT，见 `licenses/Silero-VAD-MIT.txt`。模型发布来源和校验值见 `components.json`。[模型说明](https://k2-fsa.github.io/sherpa/onnx/vad/silero-vad.html) |
| ONNX Runtime | 模型 CPU 推理 | MIT；https://github.com/microsoft/onnxruntime |
| 3D-Speaker CAM++ 中文模型 | 预训练声音特征 | Apache-2.0；https://www.modelscope.cn/models/iic/speech_campplus_sv_zh-cn_16k-common |
| FFmpeg 9.0.2 | 随软件提供的独立音频解码进程 | 从官方源码构建，LGPL-2.1-or-later；未启用 GPL、nonfree 或外部音视频库。https://ffmpeg.org/legal.html |
| imageio-ffmpeg / Gyan FFmpeg | 设置中的高级显式下载修复来源 | imageio 包装为 BSD-2-Clause；旧版下载构建为 GPL-3.0-or-later。此构建与主内置组件分别固定。https://github.com/imageio/imageio-ffmpeg |

安装包与便携包均包含 `components/ffmpeg/ffmpeg.exe`。首次使用自动采用该文件；客户无需安装 FFmpeg、Python 或另选程序路径。程序通过命令行启动独立 FFmpeg 进程，不链接 FFmpeg 库。

主内置 FFmpeg 的文件 SHA-256、字节数、官方源码校验值及源码资料成员校验值见 `components.json` 的 `ffmpeg`。官方源码与本次构建脚本、配置、许可随软件置于 `sources/ffmpeg/`，可离线取得；构建说明见 `licenses/FFmpeg/BUILD-INFO.txt`，源码说明见 `licenses/FFmpeg/SOURCE-INFO.md`，完整 LGPL 文本见 `licenses/FFmpeg-LGPL-2.1.txt`。本软件尊重相关许可授予的复制、修改和再分发权利，相关开源组件按其各自许可提供，且按许可不提供担保。

FFmpeg 中的相关代码基于 Independent JPEG Group 的工作：This software is based in part on the work of the Independent JPEG Group. Unmute 随附的 `libavcodec/jfdctfst.c`、`libavcodec/jfdctint_template.c` 和 `libavcodec/jrevdct.c` 与 FFmpeg 9.0.2 官方源码一致。随附源码完整保留了原版权、许可及免责声明。

`components.json` 的 `legacyFfmpegDownload` 保留原固定 imageio/Gyan 下载来源及校验值，仅用于用户在高级设置中主动发起的兼容修复。该 Gyan GPL 构建不作为主内置 FFmpeg 分发；其使用者可在下载后查看 `ffmpeg.exe -L` 及上游构建资料 https://www.gyan.dev/ffmpeg/builds/ 。

模型文件、来源、校验值和版本在 `assets/models/model-manifest.json` 中。声音向量不与不同版本或不同预处理产生的向量混合。
