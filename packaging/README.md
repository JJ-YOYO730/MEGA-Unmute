# Windows 发布构建

发布版使用 ReadyToRun 预编译以减少启动时的 JIT 开销。构建使用仓库锁定的 .NET SDK 和 win-x64 运行时。[Microsoft ReadyToRun 文档](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run)

用户运行安装版和便携版均不需要 .NET SDK 或 Python。构建需要固定的 .NET SDK 10.0.404；默认查找 `%LOCALAPPDATA%\MeetingAudioAgent.BuildTools\dotnet-10.0.404\dotnet.exe`。

在仓库根目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish.ps1 -Version 0.32.0.4 -VersionedPublish
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\verify-release.ps1 -Version 0.32.0.4 -VersionedPublish
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-installer.ps1 -Version 0.32.0.4 -VersionedPublish
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-installer-upgrade.ps1
```

`publish.ps1` 发布自包含的 Release / win-x64 版本，校验固定 CAM++、Silero VAD 模型和分发文件，生成便携 ZIP、中文安装器和 SHA-256 清单。代码冻结、集成测试和第三方许可归档完成后运行。指定 `-VersionedPublish` 时，`-SkipPublish` 从现有 `artifacts/publish/0.32.0.4/win-x64` 重新打包。`-SkipInstaller` 只生成便携包。未指定 `-Version` 时，发布脚本使用 `Directory.Build.props` 中的版本号。主程序发布与其他编译过程不要同时运行。

输出位于 `artifacts/releases/0.32.0.4/`。

- `Unmute-0.32.0.4-win-x64-portable.zip`
- `Unmute-0.32.0.4-win-x64-Setup.exe`
- `package-manifest.json`：程序内文件名、大小和 SHA-256；清单自身由外层校验清单覆盖。
- `release-manifest.json`、`SHA256SUMS.txt`：最终分发物校验值和构建工具出处。

模型放在 `assets/models/`，`components.json` 放程序根目录。`licenses/`、中文使用与隐私说明和第三方声明随两种包分发。FFmpeg从0.1.2起随包提供于 `components/ffmpeg/ffmpeg.exe`，发布时按固定大小和SHA-256校验；`sources/ffmpeg/`同时随附对应官方源码、构建脚本与配置，来源与构建说明见 `docs/packaging/ffmpeg-bundled.md`。终端使用者无需下载或配置组件。

## 免安装的编译工具

安装器使用 **NSIS 3.13**，来自供应者 electron-userland 的官方构建依赖发布 **nsis@2.0.4**：

- [发布页](https://github.com/electron-userland/electron-builder-binaries/releases/tag/nsis%402.0.4)
- [发行包](https://github.com/electron-userland/electron-builder-binaries/releases/download/nsis%402.0.4/nsis-bundle-3.13.tar.gz)
- 发行包 SHA-256：`c18e9ad9684cf4c5bbd7b768cbf1b056d40771d7bd9ae1b513346452decf89d2`，与发行页 `digest256` 一致。
- Windows `makensis.exe` SHA-256：`d9992e27ce2f641d7bfc87607e7d3f71603c01e05ade09b188e1c7b8db1640de`。

`initialize-build-tools.ps1` 校验固定归档，仅解压至 `%LOCALAPPDATA%\MeetingAudioAgent.BuildTools\nsis-2.0.4`。不启动构建工具安装器，不提升权限，不注册工具、不改 PATH。构建仅使用 NSIS 的内置功能与 System 插件；不分发包内其他社区插件或 elevate.exe。NSIS 许可随程序归档。完整工具固定值在 `build-tools.lock.json`。

## 安装与隔离验证

标准安装需要用户点击向导的安装按钮，默认目录为 `%LOCALAPPDATA%\Programs\MeetingAudioAgent`。卸载记录写入当前用户 HKCU，开始菜单和桌面快捷方式可选。程序目录必须名为 `MeetingAudioAgent`，现有非空目录须有本产品安装标识。安装器拒绝程序目录或发布文件中的目录联接和符号链接。

从 0.16.0 升级时，安装器复用已注册的目录、安装标识和卸载键，按已存在的快捷方式预选组件。确认安装后，新的快捷方式显示为 Unmute，旧链接按程序或卸载器目标清理。若当前用户的 Run 中已有用旧显示名登记、且直接指向该安装的启动项，升级沿用其命令、类型和已有的 Windows 启用状态。

卸载逐一删除编译时发布清单中的程序文件，不递归删除整个目录。用户录音、LocalAppData 中的数据、人物样本、设置与密钥均保留；放在程序目录中的未知文件也保留。旧版额外文件若未列入当前版本清单，会保留在目录中，发布流程没有声称支持清除旧版遗留文件。

`test-installer.ps1` 以 `/EXTRACTONLY` 提取程序到工作区，校验全部文件的 SHA-256，再验证卸载保留未知文件、非空目录和 junction 拒绝，以及宿主卸载键和快捷方式的前后状态。结果在 `artifacts/validation/0.32.0.4/installer-smoke/result.json`。提取模式与普通模式以不同标记隔离。

`test-installer-upgrade.ps1` 用校验过的 0.16.0 安装包建立模拟安装目录，并编译一份使用私有注册表文件和隔离快捷方式目录的测试安装器。普通安装流程在隔离区验证原目录复用、文件校验、卸载列表、快捷方式选择和启动项迁移、模拟资料读取。结果在 `artifacts/validation/0.17.0/installer-upgrade/result.json`。

构建完成后仍需 root 的独立代码审阅、发布主程序冒烟与目标环境验收。

不编译主程序而单独复现安装器隔离检查：`powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-installer-fixture.ps1`。该命令以两个合成文本文件（含中文子目录）编译同一份安装器并运行上述保护检查。结果仅代表安装器 fixture 验证，不能替代最终程序包验收。

构建工具的解压路径保护回归：`powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-build-tools-guard.ps1`。它只在 BuildTools 的独立随机临时目录创建 fixture，覆盖归档路径、解压目录、`nsis-bundle`、编译器、许可文件和任意深层子目录的 junction 拒绝，校验工作区内链接目标没有新增或改动文件。不会下载或改动真实 NSIS 工具树，结果在 `artifacts/build-tools-guard/result.json`。
