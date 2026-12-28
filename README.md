# Unmute（Windows 会议录音、转写与纪要桌面应用）

- **最新版本**：[标准正式版 Releases 下载](https://github.com/JJ-YOYO730/MEGA-Unmute/releases/latest)。在 **Assets** 中选择 Windows x64 的 `Setup.exe`（安装版）或 `portable.zip`（便携版）。
- **AI 一键下载、配置与使用指南**：[查看指南](docs/Unmute-AI-一键下载配置与使用指南.md)

> **快速上手**：可将本仓库地址交给具备本机操作能力的 AI，让 AI 读取上述指南与本 README，自动完成下载、SHA-256 校验、安装、非敏感配置与验收（涉及登录、实名与 API Key 粘贴时由本人安全接手）。

---

# Unmute

当前版本见 `Directory.Build.props`，各版本变化见 [更新记录](CHANGELOG.md)。

独立的 Windows 桌面软件。选择录音文件夹后，按 4 分钟生成处理副本，使用自己的千问接口转写、区分说话人，在本机维护人物声音档案，并通过独立文字模型生成固定模板的会议纪要。

可从“会议录音”开始录制，也可通过“导入录音文件夹”读取已有音频。批量导入会核对已有库和本批文件，完全相同的录音沿用已有记录，疑似重叠保留给用户核对。开启“自动运行”后，新录音满足结束规则时进入自动转写与纪要流程。

## 使用

1. 安装 Windows x64 版，或将便携版完整解压到新文件夹后运行 `MeetingAudioAgent.App.exe`。音频工具与人物模型已随正式软件包提供。
2. 到「设置」分别配置「语音转写」和「会议纪要」的服务地址、模型及密钥。语音服务地址或工作空间改变时，重新填写语音密钥。在「设置 → 录音 → 会议归档文件夹」中选择保存位置。点「打开归档」，按周、日期和会议查找录音、转写稿与 HTML 纪要。
3. 点击始终可见的“导入录音文件夹”（Ctrl+O），选择录音所在文件夹。在“全部录音”中选择需要处理的录音，点击“开始转写”。若之前已经手动暂停，还需点击“恢复转写”。
4. 从“今日概览”或“全部录音”打开会议，阅读纪要；点击“原始转写与试听”核对时间戳、试听、修正文稿和命名人物。修订当前句可按 Ctrl+S，跨句草稿可“保存全部修订”。
5. 新安装默认启用自动录音、转写和整理。录音与自动处理各有开关。留意「等待配置」「仅自动转写」「仅自动整理纪要」「全自动运行」等状态。通过「更多」可分别定位纪要和转写稿。生成、重试、更新当日重点和连接测试可能产生费用。
6. 在“今日概览”查看时间线、带来源的重点和待办事项。像 `20261117_141426` 这样的完整时间自动成为开始时间。可在“更多 → 会议信息”修正时间。

在「设置 → 录音 → 录音设备」可打开「自动标注发言人（钉钉、企业微信、飞书）」。录音时在本机读取会议窗口的发言提示，转写后按时间对齐。人工更正和明确匹配的本地声纹优先。关闭开关会停止采集并隐藏会议页面标注，已生成的外部导出可用当前设置重新导出。可先开启「用会议标注学习声纹」，保持「允许写入人物档案和声纹库」关闭，在人物页查看或重置模拟记录。

企微会议会排除“某某的屏幕共享”等共享标题。在共享过程中，只有明确的发言提示才用于识别。会议窗口被其他应用覆盖时，程序可以继续读取企微提供的发言状态，无须将窗口切到前台。最小化时依赖仍在更新的可见小窗。窗口不提供状态、姓名冲突或音频证据不足时会跳过。新检测路径不会单独用来学习声纹。

侧栏提供“今日概览、全部录音、我的跟进、人物、设置”。纪要与转写原文随当前会议打开。Ctrl+F 搜索录音，Alt+左箭头返回。日常使用的音频组件和人物模型随软件提供，其余选项位于默认收起的“高级设置”。

未保存草稿会在本次运行中的页面切换时保留，退出时提醒；关闭普通窗口会进入托盘，真正退出前仍需保存。浏览、搜索和刷新不会重新生成纪要；正常启动可能恢复已保存的后台任务。

完整操作见 [使用说明](docs/使用说明.md)，数据位置和网络传输见 [数据说明](docs/数据与隐私.md)。

### 归档核对

如需在本机检查归档，在源码目录运行 `python scripts/inspect-archive.py --data-root "<应用资料目录>"`。脚本按会议 ID 比对已索引的转写和纪要，只读检查。加 `--hash-audio` 可逐个校验音频，耗时取决于录音大小。默认输出省略路径，`--include-paths` 会显示本机文件位置。

## 功能

- 目录递归扫描、音频后缀筛选、稳定性检查、人工完成确认、内容去重。
- 单声道 16kHz PCM WAV，按样本精确分为不超过 240 秒的片段。
- `qwen-audio-3.1-asr-flash` 原生 DashScope 请求，启用说话人区分，保留原始响应和用量。
- SQLite 持久任务；已完成片段复用，断线或崩溃后不确定的请求等待使用者决定重发。
- 本地 CAM++ 声音特征、人物样本库、跨录音匹配、人工锁定、改名与纠错。
- 带时间戳的阅读和试听，支持 TXT、Markdown、SRT、「JSON 分享」及「JSON 含原文」。分享前请复核正文和姓名。
- 每位 Windows 使用者独立保存配置和声音档案；密钥通过当前用户的 DPAPI 保护。
- 录音分片统一限速转写，整场有效转写一次提交生成纪要，带原始时间戳和说话人。程序先在本地修正含义明确的任务分类。只有分类仍无法确定时，才会用同一份转写自动重试一次，可能额外计费。
- 今日时间线、带来源的重点和行动项；纪要与首页辅助数据分别保存。
- 个人承诺与待交付、跨天提醒、会前回顾和带原文依据的本地查询。
- 固定四栏母版、HTML/正文复制导出、人工修订与版本历史。失败重试复用已成功整理的步骤。
- 统一的 Windows 键盘导航、搜索和返回操作；长文本阅读、明确的保存状态及跨句草稿保留。
- `--review-only --data-dir <资料目录>` 从已有资料建立无密钥的离线预览副本，不发送模型请求；该副本不作为备份。

## 运行与离线预览

发布目录为 `artifacts/releases/<版本>/`，安装包为 `Unmute-<版本>-win-x64-Setup.exe`，便携包为 `Unmute-<版本>-win-x64-portable.zip`。可运行目录为 `artifacts/publish/<版本>/win-x64/`。便携版需要完整解压并保留子目录。

如需在已有结果上检查界面，先从托盘退出使用这份资料的程序，在解压后的程序目录运行：

```powershell
.\MeetingAudioAgent.App.exe --review-only --data-dir "$env:LOCALAPPDATA\MeetingAudioAgent"
```

预览仅复制数据库与必要配置到临时目录，不复制密钥，禁止音频和文字服务请求；修订保存到临时副本，设置与处理操作不可用。存在排队或生成中的文字任务时会拒绝预览，应待原任务结束并退出原程序后重试。它不会停止或修改原任务，也不完整复制原音频、声音样本和导出物，不能用于备份或迁移。需要保留预览中的修订时，请显式导出。完整边界见 [使用说明](docs/使用说明.md#离线预览已有资料)。

## 开发

旧版 Windows 10 启动兼容包可用以下命令生成。此变体取消 Unmute 启动程序的 CET 兼容标记，保留自包含 .NET 10 运行时。它面向旧系统在界面打开前出现的 CLR 启动闪退，目标电脑仍需验证。

```powershell
.\scripts\publish.ps1 -VersionedPublish -LegacyWindows10
```

需要 `global.json` 指定的 .NET 10 SDK（10.0.404，允许同系列补丁）；直接使用发布版不需要 SDK 或 Python。在项目根目录执行：

```powershell
$dotnet = Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools\dotnet-10.0.404\dotnet.exe'
& $dotnet build MeetingAudioAgent.sln -c Release
& $dotnet test MeetingAudioAgent.sln -c Release
& $dotnet run --project src/MeetingAudioAgent.App -c Release -p:UiTests=true -- --smoke-test
& $dotnet run --project src/MeetingAudioAgent.App -c Release -p:UiTests=true -- --minutes-smoke-test
# 界面走查：900×620 DIP（100%、125%、150%）、1366×768（100%）和 1920×1080（125%）逐页截图，记录实际尺寸与缩放
& $dotnet run --project src/MeetingAudioAgent.App -c Release -p:UiTests=true -- --review-only --data-dir <资料副本> --ui-tour <输出目录>
# 外框、纪要、跟进、录音和伙伴卡片操作检查。使用无密钥、关闭自动录音与自动处理的可写测试副本。
# 在副本中创建空的 scan-inbox 文件夹并将其设为唯一输入目录。
& $dotnet run --project src/MeetingAudioAgent.App -c Release -p:UiTests=true -- --data-dir <测试资料副本> --no-tray --ui-actions <输出目录>
.\scripts\publish.ps1 -VersionedPublish -DotnetPath $dotnet
.\scripts\verify-release.ps1 -VersionedPublish
```

`publish.ps1` 和 `verify-release.ps1` 不传 `-Version` 时使用 `Directory.Build.props` 中的版本。若 SDK 安装在其他位置，将 `$dotnet` 指向对应的 `dotnet.exe`。smoke、`--ui-tour` 和 `--ui-actions` 只在 `-p:UiTests=true` 的构建里可用，普通构建会忽略这些参数。两个 smoke 入口使用隔离测试资料，不需要运行个人资料上的付费处理。正常运行开发版可使用 `& $dotnet run --project src/MeetingAudioAgent.App -c Release`；其默认资料与安装版相同，需要隔离时传入 `-- --data-dir <资料目录>`，仅检查已有资料时同时传入 `--review-only`。

发布由 `scripts/publish.ps1` 生成自带运行时的便携包和 Windows 安装包；安装包需要 NSIS。模型与组件来源、版本和校验值在 `assets/`；模型权重不放入 Git。首次构建发布物时，按 `assets/models/model-manifest.json` 的 source 准备模型并核对 SHA-256，按 [打包说明](packaging/README.md) 准备固定版本的音频组件与源码材料。

设计与实施计划在 `docs/superpowers/`。实际验证结果在 `docs/验收记录.md`；身份效果需结合自己的录音及样本继续校准。

会议纪要的模板来源、接口与持久化设计见 `docs/meeting-minutes/`，0.2.0 验收见 [会议纪要交付记录](docs/meeting-minutes/07-delivery.md)。隔离测试使用合成录音及受控响应，不代表真实供应商输出质量已经验证。
