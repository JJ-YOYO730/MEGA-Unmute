# 会议纪要增量 UI 整合建议

检查及实施日期：2026-11-17。仅使用项目源代码、批准母版和隔离合成数据；没有读取用户密钥、用户会议或本机配置。下方“实施结果”是当前代码与验证记录，其后为实施前的接缝分析。

## 实施结果

- 导航保持六个原生页签：今日0、录音1、会议详情2、原始转写3、人物4、设置5。今日为默认主页（含全新配置）。内部使用 `AppPage`；原 `SelectPage(0..3)` 保留映射到1/3/4/5，兼容原自动化入口。原 Detail/Persons 源代码未修改。
- 今日页提供日期切换、回到今天、只读刷新、完整会议状态、可靠开始/结束时间、摘要、覆盖说明、未知时间另列、重点来源跳转、待确认持久化勾选。窗口宽度低于1120时，重点与待确认移到时间线下方；返回保留原日期与滚动位置。
- 会议详情单独显示真实整理阶段、失败/不确定、部分/过期/人工修订/待采用状态；正文只按批准母版四节呈现。固定 HTML 原样另存、打开和导出；复制/文字导出只使用同一 `MinutesArtifact.PlainText`，不混入首页辅助内容。重试仅针对纪要，不重新发送音频；重新生成有明确费用确认；版本预览和采用分别操作。
- 原生 `FlowDocument` 读取批准 JSON，依次映射总结、智能章节、关键决策、金句时刻。保留总结看板、三级主题、流程、表列、a/b/c其他决策、引语和反馈位置；章节时间用常规字重、标题加粗。实际固定 HTML 位于 `assets/minutes/approved-minutes.html`，由 `ApprovedMinutesTemplate` 读取及校验。
- 文字修订只编辑现有叶字段，不增删章序、字段或数组；日期、录音位置、金句原文与说话人锁定。保存同时携带基准版本ID和编辑revision。后台刷新、从首页重进同一会议、保存期间继续输入均保留草稿；切换其他会议前提示未保存修订。元数据保存检查会议ID、导航revision与输入revision，避免异步完成覆盖新表单。
- 设置保留全部音频能力；独立“文本整理服务”折叠区提供地址、模型、PasswordBox、单独Key状态、连接测试、清除Key和默认关闭自动整理。超时、限流、输入/输出限制、时区与参数兼容放高级区。测试只使用固定短文本并且不保存表单；文本Key不复用ASR Key。

编译：`dotnet build src/MeetingAudioAgent.App/MeetingAudioAgent.App.csproj -c MinutesUi --no-restore`，0警告、0错误。使用任务提供的固定.NET SDK10.0.404。

真实WPF隔离验证：

- 原有 `--smoke-test` 成功，报告 `%USERPROFILE%\AppData\Local\Temp\MeetingAudioAgent-Smoke\20261117-214912-b8dce922\smoke-report.json`。保留原4页的搜索/筛选/多选、全部命名控件与按钮可达、双尺寸、长内容、编辑/重匹配延迟保护、人物和导出检查；只更新物理页签映射与首次进入今日的预期。
- 新 `--minutes-smoke-test` 成功，报告 `%USERPROFILE%\AppData\Local\Temp\MeetingAudioAgent-Minutes-Smoke\20261117-215025-def39dc3\minutes-smoke-report.json`，外网请求0。已人工检查同目录 `minutes-completed.png`、`today-1320x880.png`、`today-1050x700.png` 的实显；覆盖已完成详情、宽屏主次分栏和窄屏纵排。完整新流程及并发验证由root独立整合检查维护，不能将假服务通过解释成真实文本服务联调通过。

公开验证接缝：`Today.RefreshAsync/SelectDayAsync/Day`；`Minutes.LoadAsync/RefreshAsync/BeginMinutesEdit/SetEditedField/GetEditedField/SaveCurrentEditAsync/HasUnsavedMinutesEdit/CanonicalPlainText/ExportMinutesToAsync`；`Settings.TestTextConnectionAsync`；`MainWindow.OpenMeetingAsync/OpenTranscriptAsync/Navigate`。

## 建议界面

主导航建议为“今日 / 录音 / 会议详情 / 人物 / 设置”。今日是正常启动的主页；全新用户缺录音目录时仍进入设置。现有转写详情整体保留在会议详情的“原始转写”次级页，保留现有控件和公开方法，不重写试听、修订、人物归属和声音注册逻辑。已有录音双击进入会议详情；“查看转写”可直接打开原始转写次级页。今日时间线打开纪要次级页。

今日页采用原生 WPF：上方日期选择器（前一天、日期、后一天、回到今天），中间左侧为按时间排列的会议卡片，右侧为“今日重点 / 待确认”；小窗口改为上下顺序，或使用单一滚动容器维持全部入口可达。卡片显示时间、会议名、录音/整理状态、可用时长和简短摘要。空态分清“当日没有录音”和“有录音，尚未整理”；不把未整理内容显示为结论。重点与待确认每条保留会议来源，点击回到相应纪要。

会议详情上方保留标题、录音状态和返回今日；纪要区提供整理/重新整理、生成状态、失败原因、导出纪要、打开原始转写。未整理时使用空态说明；整理中的录音仍可查看原转写。新请求失败不能覆盖已有成功纪要。纪要页面和原转写导出应有不同明确名称，原 Markdown/TXT/SRT/JSON 导出保留。

## 固定母版的呈现选择

初始代码没有 HTML 母版、WebBrowser 或 FlowDocument。实施时已核对批准母版并采用上方原生映射方案；以下为当时技术取舍依据。

建议以强类型 canonical 纪要对象作为唯一内容来源；固定章名、章序、表格列、空字段行为、模板版本等由母版确定。模型只提供字段，不提供可执行 HTML。应用和导出使用同一已校验的结构及模板版本，避免界面与导出各自加工而产生差异。

- 若必须保留母版的 HTML/CSS 外观：优先评估可用的现代网页承载方式；若此次不能引入新依赖，只能将母版输出为静态、无脚本、无外链的 HTML 并在 WPF WebBrowser 中验证实显。不能假设其兼容现代 CSS 或 JavaScript；它包装的是原生 WebBrowser ActiveX 控件。[Microsoft WPF 文档](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/app-development/wpf-xaml-browser-applications-overview) 与 [NavigateToString API](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.webbrowser.navigatetostring?view=windowsdesktop-10.0)。
- 若用户固定格式要求的是章名、顺序和表格内容，而非原 HTML 版式：FlowDocumentScrollViewer 可以无依赖实现中文连续阅读、段落、列表、表格、文本选择与缩放。设置 Microsoft YaHei UI、中文语言、单列、有限阅读宽度、适当行距。它会随窗口重排，不能声称与原 HTML 像素级一致。[Microsoft Flow Document 文档](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/flow-document-overview)。

最终应选一种界面渲染，不能为避开兼容问题悄悄替换用户固定格式。原 HTML 可作为导出母版保留，但若界面选用原生文档，必须以同一 canonical 结构完整映射并按母版逐节检查。

## 现有字段与接缝

| 位置 | 当前能力 | 本次所需接缝 |
|---|---|---|
| `AppServices` | 持有 Paths/Settings/SettingsService/Voice/Engine；可注入 IAsrClient 和 IVoiceService；负责释放 | 独立文本客户端/纪要服务注入与释放，允许离线假客户端验证 |
| `MainViewModel` | 只持有 Recordings/Persons，Engine 状态事件后 Dispatcher 刷新集合 | SelectedDate、每日会议卡、重点/待确认集合、独立纪要状态刷新，不覆盖正在编辑的草稿 |
| `RecordingSummary` | ID、名称、状态、来源/快照、时长、完成片数、错误；没有录音日期 | Core 提供确定且持久化的录音时间及其来源；不要由 UI 临时读取文件修改时间冒充会议开始时间 |
| `RecordingDetailView` | 编辑恢复、试听句/范围、人物归属、创建人物、注册声音、重匹配、错误片重试、导出 | 原控件/方法整体保留；只增加从纪要跳转入口或父级次级页 |
| `SettingsView` | 基础四项 + 自动转写；高级折叠；独立底部保存区；不回显 Key | 基础区明确分“语音转写 / 文本整理”；增加独立服务地址、模型、PasswordBox、Key 状态、连接测试、自动整理开关 |
| `SettingsService` | DPAPI CurrentUser 单独保存 ASR key；JSON 只存非密钥配置；空密码保留旧 Key | 文本 Key 使用不同路径及方法；不能复用、复制或替换原 ASR key |

文本测试按钮应只发送固定短测试文本，以当前待保存的地址/模型和当前输入 Key 或已保存 Key 测试；显示服务/模型可用或明确错误，不发送会议正文。测试操作不应暗中保存整个表单。自动整理需有自己的默认关闭开关，说明发送的是转写文本；不复用“自动处理新录音”的音频发送授权。单次手工整理可在配置就绪时直接操作。

## 原入口保留清单

- 录音页：本地扫描、开始选中、暂停/恢复、录音已完成、查看转写、刷新、搜索、状态筛选、Extended 多选及刷新保留选择。
- 原转写页：试听选中句、停止、范围试听、文本保存/恢复、原导出格式、人物归属/范围/锁定、新人物、声音注册、重匹配、片状态及重试/不确定处理。
- 人物页：原姓名、合并、样本管理、备份/删除等全部操作，保留其现有实现。
- 设置：全部现有基础和高级字段、密钥清除、组件导入/备用下载及模型状态；托盘打开、暂停/恢复、退出保存进度。

## 必须同步的验证耦合

`MainWindow` 目前硬编码页面索引：录音0、转写1、人物2、设置3；`InitializeAsync` 无目录时进入3，录音双击进入1，`SelectPage(int)` 直接设置 SelectedIndex。插入今日或合并详情时，应改成命名导航入口，再统一更新调用者。

`UiSmokeChecks` 强绑定四页：Names[4]、PageRoot switch、page < 4 循环、设置 page==3、详情 page==1、每页焦点的 switch、四页截图说明。原 Detail 控件被放进次级页后，进行其可达性/焦点检查前必须显式打开原始转写页。不要删除旧控件检查来让新界面通过。

`SmokeTestRunner` 同样循环四页、SelectPage(1/2/3)、断言全新用户索引3，并依赖 Detail.LoadAsync/SelectUtterance/EditedText/SaveEditorAsync/RematchCurrentAsync/ExportToAsync、Sentences/RangeStart/RangeEnd；延迟保存与重匹配期间切换句/录音不得覆盖新草稿。保留这些公开接缝及原并发保护。

原 UI 检查验证 1050×700 与1320×880 DIP、全部命名控件与按钮滚动可达、长中文内容原字符串保留、搜索/筛选/多选、设置默认高级折叠及折叠后保存不改值、普通字重、高对比选中前景、减少动态仍显示忙碌文字。新增今日和纪要也需两个尺寸的空态/有数据/错误/长内容检查，使用合成内容与假文本客户端；保持零真实会议、零真实密钥、零外网请求的冒烟边界。

建议新增关键场景：前后日期和回今天；无会议/未整理/成功/失败卡片；重点及待确认的来源跳转；固定母版章名/顺序/表头及长段落；成功版本在失败后仍保留；文本测试不保存草稿与不发送会议；独立 ASR/Text key 删除互不影响；自动整理默认关闭与启用后去重；原全部转写操作仍可达。
