# 随软件提供 FFmpeg

0.1.2 的安装包和便携包必须包含 `components/ffmpeg/ffmpeg.exe`。程序按 `AppContext.BaseDirectory` 定位，首次启动即可解码录音，客户无需安装组件或选择 FFmpeg 路径。设置中的手动选择及下载修复保留为高级操作。

## 固定输入与来源

主内置版本从 FFmpeg 官方 9.0.2 源码构建。原始归档为 `ffmpeg-9.0.2.tar.xz`，12,040,788 字节，SHA-256 为 `8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e`。下载地址为 [FFmpeg 官方发布归档](https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz)。

`assets/components.json` 的 `ffmpeg` 固定最终 exe 的版本、路径、字节数和 SHA-256，以及随包源码资料的逐文件索引。更新组件时必须一起更新二进制、源码资料、校验索引及构建记录；不能只改版本文字或放入任意同名文件。

构建脚本为 `scripts/build-bundled-ffmpeg.ps1`，默认产物在 `artifacts/ffmpeg-build/output/ffmpeg.exe`，源码资料在 `artifacts/ffmpeg-build/sourcekit/`。构建工具仅在开发机使用，不安装到客户系统，也不随客户软件分发。具体编译器、完整配置参数和 DLL 依赖记录随本次产物归档。

## 许可与源码交付

本构建禁用 GPL、nonfree 和外部音视频库，保留录音处理所需的原生解码、封装读取、重采样及 PCM 输出。主程序以独立命令行进程调用 FFmpeg。最终许可和配置以随包 `BUILD-INFO.txt`、FFmpeg 的 `-version` / `-L` 输出及官方源码为准。

每个客户软件包都携带 `sources/ffmpeg/`：官方原始源码归档、构建脚本、配置及完整许可。`licenses/FFmpeg-LGPL-2.1.txt` 和 `licenses/FFmpeg-LICENSE.md` 提供许可原文及 FFmpeg 许可说明，`licenses/FFmpeg/SOURCE-INFO.md` 说明源码对应关系。客户可离线解包取得这些材料，无须依赖持续在线的源码网站或额外的书面源码供应承诺。

原始 `config.log` 包含 configure 生成的 shell 变量转储，不进入客户包。`CONFIGURE-RECORD.txt` 只记录固定开关和 configure 正常输出摘要；完整构建开关保留在 `BUILD-INFO.txt`，最终配置保留在 `config.h`、`config_components.h` 和 `config.mak`。

新发布必须继续保留许可和版权声明、源代码及重建所需脚本，并核对对应性。[FFmpeg 官方许可说明](https://ffmpeg.org/legal.html) 要求源码与发布二进制对应并说明构建方式；完整条款以随附许可文本为准。

## 构建与发布

FFmpeg 会把配置时的编译器路径写进可执行文件，源码资料也会记录构建路径。发行构建应把工作目录和工具目录设在个人 Windows 用户目录之外。

```powershell
$build = Join-Path $env:SystemDrive 'UnmuteBuild\ffmpeg'
$tools = Join-Path $env:SystemDrive 'UnmuteBuild\ffmpeg-tools'
./scripts/build-bundled-ffmpeg.ps1 -BuildRoot $build -BuildToolsRoot $tools
```

将对应的 `output/ffmpeg.exe` 和 `sourcekit/` 放入仓库的 `artifacts/ffmpeg-build/`。按新构建更新固定校验值，并将新的 `BUILD-INFO.txt`、`SOURCE-INFO.md` 原样复制到 `assets/licenses/FFmpeg/`。

```powershell
./scripts/publish.ps1 -Version 0.30.0.14 -VersionedPublish
./scripts/verify-release.ps1 -Version 0.30.0.14 -VersionedPublish
```

发布前会先核对 FFmpeg 的固定 SHA-256 和字节数，然后复制到安装包载荷。已核对的构建缓存可离线复用；`-FfmpegBinaryPath` 可指定相同校验值的离线输入。缺少主内置构建时发布失败并给出构建命令，不会以旧 GPL 下载构建或终端用户机器上的 FFmpeg 替代。

源码资料只按 `sourceFiles` 中的明确索引复制，每个文件都检查字节数与 SHA-256，并拒绝重复成员、目录穿越及链接。便携 ZIP 逐成员核对内容，安装器使用同一份显式载荷清单，`ffmpegBundled` 必须为 `true`。发布过程不执行安装器，不更改程序的数据保存或卸载删除规则。

原 imageio-ffmpeg 0.8.1 / Gyan 9.0.2 GPL 下载来源保存在 `legacyFfmpegDownload`，仅供高级显式下载修复。它的 exe SHA-256 为 `3256173f3f8bffd7df12227c68adf68025edb1832273a9530688a7bb1ed8edec`，与主内置组件分开核对。Gyan 的数十个静态依赖完整对应源码及构建材料未作为本包的交付依据，因此本次正式包采用官方源码自编组件。
