# 0.1.2 简化设置与内置音频组件独立复核

复核日期：2026-11-17。复核者独立于本轮实现，只写本报告，不改生产代码。依据用户“所有用户都当作没有装 FFmpeg，随软件内置，设置尽量少手配”的新要求，按 `DESIGN.md`、`08-simple-setup-design.md`、原功能基线及 Impeccable distill/polish 原则复核。

## 最终结论

**Approve（本轮范围）。** 0.1.2正式发布版应用的20组验收、完整发布材料校验及便携ZIP逐成员独立校验均已完成；新增阻断项为0。默认设置突出四项必需输入，随软件提供可运行的FFmpeg与人物模型，原高级能力、旧配置和上传授权规则保留。

补充独立发现已修正：`Resources/BundledAudioSmokeFixture.mp3`原被通用`**/*.mp3`忽略，现已添加仅匹配该合成资源的精确例外；该必需资源须随本次源代码保留，正式App DLL已核包含完整48,812字节资源。fresh初始化后已加入`Pages.SelectedIndex == 3`断言，在截图前核对实际进入设置页，不能靠之后手动切页掩盖启动问题。

## 已核对证据

| 证据 | 结果及支持范围 |
| --- | --- |
| `%TEMP%/MeetingAudioAgent-Smoke/20261117-200341-f0d7fb89/smoke-report.json` | success=true；17组检查、2次内存ASR、0次外网请求；隔离合成录音与临时配置，无真实密钥 |
| 同目录 `ui-checks.json` | success=true；632条观察，618条含fits的记录均通过；1050×700、1320×880 DIP；6次基础/高级披露检查，正常窗口9项基础入口首屏断言 |
| `artifacts/simple-setup/final/published-run.json`、`smoke-report.json` | 正式0.1.2发布目录中的App实际运行`--smoke-test --require-bundled-audio`；ExitCode=0，20组检查，2次内存ASR、0次外网请求；原始临时目录20261117-204551-6afa2deb，原始与归档报告hash一致 |
| final的`ui-checks.json`与fresh截图 | 新正式程序仍为632条观察/618条fits失败0；实际查看fresh两尺寸、最终有数据基础页及高级展开图。全新配置自动进入设置页，使用默认输出，无密钥、自定义工具或模型路径；组件双就绪，自动处理关闭，高级折叠 |
| final的`audio-bundle-check.json`及合成文件独立复算 | 发布目录BB7D…408B内置exe；独立重算7个源/处理/分段文件hash并用独立WAV解析核对PCM头与连续样本，均匹配。中文空格路径下241秒WAV为3,856,000样本，分为3,840,000+16,000；MP3为48,000样本；源hash不变 |
| 该轮基础、展开和长内容截图 | 实际查看设置页1320×880/1050×700基础状态、1320×880高级展开、1050×700长内容高级展开及有数据状态；未用布局断言代替视觉判断 |
| 四页XAML与当前HEAD对照 | 67个现有命名控件的名称和类型均保留；原Click、SelectionChanged、TextChanged、MouseDoubleClick、RequestNavigate绑定无缺失；该数字为0.1.1当前HEAD，区别于更早54项基线 |
| Core/Voice生产差异 | Core仅音频工具定位改为新FfmpegLocator；转换参数、分段、ASR、声纹、数据库及导出算法无本轮改写；Voice生产源码无差异 |
| 原27个受保护源码hash独立重算 | 26个一致；唯一不同为AudioService.cs，差异限定位委托；新增FfmpegLocator不在旧索引内 |
| `artifacts/test-results/simple-setup/*.trx`摘要 | Core在20:03:01为64/64；Voice初次20:03:18为19/20，比较报告写入时因预设输出父目录尚未创建而发生DirectoryNotFoundException。创建报告目录、未改Voice源码后，最终20:04:51完整重跑20/20；最终合计84项通过 |
| 最终`verify-release.ps1 -Version 0.1.2`独立重跑 | Verified 543 payload files、portable ZIP和release SHA-256 indexes；package/release的version均0.1.2、selfContained/ffmpegBundled均true；发布App实际ProductVersion为0.1.2加源码标识 |
| 独立ZIP实现与显式安装清单核对 | 实际发布543文件=ZIP543个唯一成员，全部内容hash一致；manifest索引541项加自身/校验索引2项，sourcekit20成员按pin逐项核对。安装器生成的File指令恰为同一543项，原installer.nsi无本轮差异；未以该检查冒称实际安装通过 |
| 客户包边界 | ZIP无独立音频、个人设置、credential、数据库、key或config.log；App DLL包含完整合成MP3与逻辑资源名，模型、FFmpeg、对应源码和许可实际存在 |

## 设置与原生交互

- 基础页按录音文件夹、输出文件夹、HTTPS地址、个人API Key排列；正常窗口四项、自动处理授权、真实组件检测文字及高级入口均在首屏。1050×700下四项直接可见，授权说明及高级入口需向下滚动。保存区独立固定，不跟随长表单滚走。
- 高级设置采用原生Expander，默认折叠；17个高级字段及其操作按钮折叠时隐藏，主动展开后均可滚动到达。没有移除原能力或创建第二套设置模型。原生输入、PasswordBox、复选框、选择框、焦点样式与辅助功能名称保留。
- LoadValues仍初始化全部字段，SaveValues仍读取全部值。真实WPF冒烟在高级折叠时保存，并以序列化前后相等核对已有配置未被布局改写；后台刷新不回灌未保存草稿的回归仍通过。
- 自动处理默认false；地址/密钥校验、首次历史录音不自动上传、显式选中后开始的授权规则保留。密钥留空保存仍保留旧值，PasswordBox不回显，DPAPI CurrentUser实现未改；删除密钥的确认及暂停队列仍可从高级区到达。
- 基础组件状态由实际FFmpeg路径定位与人物模型状态产生。SimpleUi的缺组件/缺模型情形真实显示“尚未就绪”及恢复说明，没有因为基础页宣称“正式版随附”就伪造就绪状态。

## 内置音频组件边界

FfmpegLocator顺序为显式自定义路径 → 软件 `components/ffmpeg/ffmpeg.exe` → 软件旧 `tools/ffmpeg.exe` → 本机旧tools目录，不依赖系统PATH。有效旧自定义配置继续优先；无效显式配置给出修正或清除路径的说明，不静默换版本。相应测试源码覆盖新包、自定义优先、无效显式路径、两种旧目录回退和缺失恢复文案。

App的BundledAudioSmoke在空临时tools目录、空自定义路径下要求实际定位随附exe，并执行`-version`、48kHz双声道241秒WAV及合成3秒MP3转换；校验16kHz单声道PCM16、精确样本数、240秒分段边界、连续样本、分段hash及源文件hash不变。此检查能证明被测包本地解码/重采样/分段路径可用，不能证明全部真实录音格式、真实服务、识别质量或客户全部Windows环境。

打包采用固定二进制与sourceFiles逐文件索引、明确载荷清单、便携ZIP成员hash、随包源码/构建材料及许可。主pin20项、最终发布目录和ZIP实际成员均已通过读取校验；发布目录实际FFmpeg和官方源码hash一致，SQLite/ONNX/sherpa三个原生DLL逐个hash与既有依赖审计相同，发布目录及ZIP不存在config.log。

最终发布物位于`artifacts/releases/0.1.2/`：

| 文件 | 字节数 | 独立重算SHA-256 |
| --- | ---: | --- |
| `MeetingAudioAgent-0.1.2-win-x64-Setup.exe` | 99,894,554 | `f1e547421a0c897e9697c0093e249aa60ceacfa0eeb93f0ecac2d98142b51b1d` |
| `MeetingAudioAgent-0.1.2-win-x64-portable.zip` | 129,192,275 | `d99198c76991368fc20884263458f92fe82aa8241c5cddc7e4fc5602a846a4f3` |

新候选已独立复核：`artifacts/ffmpeg-build/output/ffmpeg.exe`为10,232,832字节，SHA-256为`bb7d6106aff7eefe6a71f091cf0a31a0cdbd5521c50292dcbeb3239d8f7b408b`。实际执行`-version`为9.0.2，`-L`声明LGPL-2.1-or-later；独立解析该PE文件的普通导入表仅有bcrypt/PSAPI/SHELL32/KERNEL32，延迟导入为空。`config.h`中GPL、NONFREE、VERSION3、SHARED、NETWORK为0，STATIC为1。

独立重算最终sourcekit全部20个索引成员的字节数和hash，差异0；随包官方源码归档hash为`8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e`，源码包中的builder与当前脚本hash相同。`cl-msvc.sh`只在无参数或单独`-nologo-`探测时从实际cl提取版本并提供英文banner，其余编译参数原样exec；脚本记录并归档该适配器，未补丁修改官方源码。原始config.log含上游环境转储，最终work/sourcekit两个具体原始日志均已删除；发行材料改用固定参数及正常stdout摘要组成的CONFIGURE-RECORD.txt，打包校验明确拒绝config.log。复核未读取原始环境变量值。脚本、完整配置、编译输出及许可共同支持此候选的构建来源；未执行第二次完整重建，不声称字节级可复现。

`artifacts/simple-setup/bundled-codecs.json`为该精确新候选对冻结合成参考的8/8格式检查，isReferenceSelfCheck=false；覆盖WAV、MP3、AAC、M4A/AAC、M4A/ALAC、FLAC、Ogg/Vorbis、Ogg/Opus，校验源hash不变、16k单声道PCM16及与参考相同的样本数。AAC按实际填充保留48,469样本，未强行假定所有格式均3秒；此证据不声称候选与参考每个音频样本相同或音质/语音准确率已测。

## 未执行与保留边界

本轮未运行安装器提取、安装或卸载，未触碰用户配置或profile；审阅源码、文档、指定合成报告及产物，独立执行只读校验和FFmpeg版本/许可查询。结论涵盖完整包内容和正式App运行，不涵盖本次新安装/卸载实测。尚未做物理键盘全遍历、Narrator、真实Windows高对比或125%/150%/200%DPI实测；报告的MoveFocus为每页一对Next/Previous，错误图是呈现注入，减少动态为进程内覆盖。原主动刷新详情会重载草稿、原全量集合刷新、原设置异常校验路径继续按已有范围保留。

## 正式包复核状态

1. 已核：最终FFmpeg二进制hash、字节数、`-version`/`-L`/构建配置与20项sourcekit索引对应。
2. 已核：正式发布目录实际运行`--smoke-test --require-bundled-audio`成功；20组报告、音频产物及新配置就绪截图通过。
3. 已核：正式便携ZIP、安装器显式载荷清单与发布校验结果一致，ffmpegBundled=true。本轮未再执行安装器提取或安装，不将App成功冒称新安装实测。

