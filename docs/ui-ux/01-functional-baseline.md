# UI 功能与保护基线（改版前）

记录日期：2026-11-17。范围：README、`docs/使用说明.md`、`src/MeetingAudioAgent.App` 的全部 5 份 XAML、对应代码、ViewModel、启动/组件安装/冒烟代码及两个测试项目的测试入口清单。本报告为改版前源码基线；不表示本次运行过测试。不读取个人配置、密钥、真实接口响应或录音正文。

## 必须保留的产品边界

- Windows 10/11 x64、.NET 10 WPF 原生桌面程序；四页固定顺序为录音、转写详情、人物、设置。保持正常窗口系统边框、缩放和托盘入口。
- 扫描仅整理本地清单。历史录音显式选择后开始；自动处理仅按已保存的策略接入新录音。输入文件只读，处理副本/导出与源文件分离。
- 转写、人物匹配、人工标注、声音注册是不同操作。编辑、导出、改名、重新匹配不增加云端转写请求。
- 暂停停止领取新任务；在途请求继续接收保存。结果不确定不能被普通重试入口自动重发；显式重发确认继续保留费用说明。
- 人工人物锁定优先于自动匹配；模型不可用仍可转写和人工标注，人物身份保持未知。
- 声音注册必须先试听同一句同一范围，确认有效、单人、无重叠、范围位于可靠片内时间范围，并经人工确认。不能把推测自动注册成样本。
- 密钥仍使用 PasswordBox、不回显；留空保存表示保留已有密钥；清除密钥需确认并暂停队列。不得为视觉演示读取真实密钥、录音或服务响应。

## 页面、入口与事件

### 主窗口 / 录音

| 入口 | XAML / 代码入口 | 行为 |
| --- | --- | --- |
| 本地扫描 | `Scan_Click` | ScanAsync → RefreshAsync；显示发现/可开始/等待/重复数量及至多四条扫描错误 |
| 开始选中 | `Start_Click` | 读取多选录音 ID；检查选中项、API 地址和已保存密钥；EnqueueAsync；提示提交数量 |
| 暂停/恢复队列 | `Pause_Click` → `TogglePause` | 切换引擎暂停状态并同步按钮、QueueStatus |
| 录音已完成 | `Confirm_Click` | 选中项不能为空；确认文件不再追加；绑定当前文件版本 |
| 查看转写 | `Detail_Click` → `OpenSelectedAsync` | 读取当前行 ID，加载详情，切换第二页 |
| 双击录音 | `Recordings_DoubleClick` | 同查看转写 |
| 刷新 | `Refresh_Click` | 刷新录音/人物/模型状态 |
| 名称或来源搜索 | `RecordingSearch_Changed` | 不区分大小写过滤 Name + SourcePath |
| 状态筛选 | `RecordingFilter_Changed` | 全部 / 等待与待处理 / 需要处理的问题 / 已完成 |
| 页签导航 | `Pages` | 录音、转写详情、人物、设置；无输入目录时启动后进入设置 |
| 关闭窗口 | `Window_Closing` | 默认隐藏到托盘并提示；`--no-tray` 则调用保存退出 |
| 托盘打开 / 双击 | `ShowFromTray` | Show、恢复 Normal、Activate |
| 托盘暂停/恢复 | `TogglePause` | 同主窗口队列操作 |
| 托盘退出 | `ExitApplicationAsync` | 阻止重复退出，停止播放、释放托盘、禁用窗口、保存/释放服务 |

主表列：录音、状态、时长、已完成片段、来源/说明；允许 Ctrl/Shift 多选。状态栏统一捕获操作异常，Activity 用计数支持并发操作，在最后一个操作完成后隐藏。

### 转写详情

| 入口 | 事件 / 方法 | 行为 |
| --- | --- | --- |
| 刷新详情 | `Refresh_Click` → `LoadAsync` | 显式重新加载当前录音；当前实现会清空编辑器/选择/范围，不能与保留草稿的后台刷新混同 |
| 句子选择 | `Sentences_SelectionChanged` | 加载文本、人物、锁定及片内起止范围；停止旧试听、清除试听确认 |
| 试听选中句 / 双击句子 | `Play_Click` / `Sentences_DoubleClick` → `PlaySelected` | 有可靠时间才播放；优先处理片段，否则源录音或快照；100ms 定时停止边界 |
| 停止试听 | `Stop_Click` → `StopPlayback` | 停定时器、移除待打开处理器、Stop/Close 媒体 |
| 本地重新匹配 | `Rematch_Click` → `RematchCurrentAsync` | 捕获录音 ID；异步结束后只更新仍在该录音的界面；保留人工锁定 |
| 保存正文 | `SaveText_Click` → `SaveEditorAsync` | 保存调用时文本；异步完成不得覆盖期间的新草稿/新选择 |
| 恢复原始文字 | `RestoreText_Click` | UpdateTextAsync(null)，受同一编辑上下文防覆盖保护 |
| 确认选定人物与范围 | `Assign_Click` | 多选句子或本片同一 RawSpeakerId 的句子；可选择未知/清除归属；先确认句数、人物及是否锁定 |
| 新建人物 | `CreatePerson_Click` | 校验姓名，CreatePersonAsync，刷新并选中新人物 |
| 试听此范围 | `PlayRange_Click` | 校验有限数值、起点非负、终点大于起点及片长边界；只在媒体打开后标记该范围已试听 |
| 人工确认并注册声音 | `Register_Click` | 校验可靠单人范围、选定人物和已试听标记；确认后注册样本到本机 |
| 导出格式 / 导出转写 | `ExportFormat` / `Export_Click` → `ExportToAsync` | Markdown、TXT、SRT、JSON；使用系统保存对话框；显示结果路径和警告 |
| 片段状态与错误处理 | 原生 `Expander`、`Chunks` | 片段、状态、错误/发送次数 |
| 重试失败片段 | `Retry_Click` | 仅 Failed/ConfigurationError；费用确认；复用成功片段 |
| 不确定：保留现状 | `Keep_Click` → `ResolveAsync(false)` | 仅 Uncertain；不重新发送 |
| 不确定：重新发送 | `Resend_Click` → `ResolveAsync(true)` | 仅 Uncertain；确认可能重复计费后重发该片 |

句子表列：时间、人物、判断、全文、锁定。人物判断区分已确认/推测/未知，不仅靠颜色表达；未知时间不能生成虚构字幕或声音样本。

### 人物

| 入口 | 事件 / 方法 | 行为 |
| --- | --- | --- |
| 选择人物 | `PersonList_SelectionChanged` | 换人物时加载姓名、目标和样本；异步样本读取完成前后核对人物 ID |
| 刷新档案 | `Refresh_Click` → `ReloadAsync` | 使用共同 ViewModel 刷新协议 |
| 保存姓名 | `Rename_Click` → `SaveNameAsync` | 捕获人物和文本草稿；本地改名，更新导出；不覆盖保存期间再次修改的姓名 |
| 新建人物 | `Create_Click` | 校验姓名，创建并选中新人物 |
| 合并人物 | `Merge_Click` | 目标必须是其他人物；确认样本及稿件引用迁移，保留合并历史 |
| 删除人物 | `DeletePerson_Click` | 确认删除人物/样本、清除稿件人物引用、正文保留 |
| 试听选中样本 | `Play_Click` | 校验本机样本存在，原生 MediaPlayer 播放 |
| 停止试听 | `Stop_Click` | Stop/Close |
| 移除声音样本 | `RemoveSample_Click` | 确认删除样本及本机副本；其他样本保留 |
| 备份声音资料 | `Backup_Click` | 系统保存对话框选择 ZIP，备份人物声音资料；提示包含声音和来源 |

人物表列：人物、样本数、模型版本；样本表列：注册时间、来源录音/片内区间、模型版本。

### 设置

| 入口 | 事件 / 方法 | 行为 |
| --- | --- | --- |
| 保存设置 | `Save_Click` → `SaveValues` | 全部值校验后保存，刷新模型状态；不在后台刷新时重新灌入表单 |
| 添加录音目录 | `InputBrowse_Click` | 系统多选目录对话框；按大小写不敏感去重 |
| 输出目录选择 | `OutputBrowse_Click` | 系统目录对话框 |
| 导入 FFmpeg | `FfmpegBrowse_Click` | 系统 exe 对话框 |
| 导入人物模型 | `ModelBrowse_Click` | 系统 ONNX 对话框 |
| 清除已保存密钥 | `DeleteKey_Click` | 确认后暂停队列、清除保护存储及 PasswordBox、更新密钥状态 |
| 安装音频组件 | `InstallComponent_Click` | 确认来源与许可；固定 HTTPS 主机、固定版本双 SHA-256、限 200MB；安装期间禁用启动按钮 |
| 取消下载 | `CancelInstall_Click` | CancellationTokenSource；清理临时文件；已有组件保留 |
| 来源 / 构建来源 / 许可 | `Link_RequestNavigate` | 仅 HTTPS，调用系统默认浏览器 |

可编辑值：每行输入目录、输出目录、递归、后缀、完成策略、稳定等待、完成标记、自动处理；HTTPS 根地址、工作空间、个人密钥、ASR 模型、并发(1–2)、超时(10–3600秒)、限流重试(0–5)；FFmpeg/ONNX 路径、匹配阈值/分差(0–1)。只读显示本机数据目录和密钥有无；密钥内容不回显。API 地址不能含账号、查询或片段；启用自动处理需地址与密钥。

## XAML 命名契约（54 个）

这些名字既被 code-behind 引用，又被冒烟代码直接访问。布局可变，名字和类型应保持；若改名必须同步全部引用并独立验证。

| 文件 | x:Name |
| --- | --- |
| MainWindow.xaml（13） | `QueueStatus`、`ModelStatus`、`Pages`、`PauseButton`、`RecordingFilter`、`RecordingSearch`、`Recordings`、`ScanSummary`、`Detail`、`Persons`、`Settings`、`Activity`、`Status` |
| RecordingDetailView.xaml（12） | `Title`、`ExportFormat`、`Sentences`、`Editor`、`PersonChoice`、`ScopeChoice`、`LockIdentity`、`NewPersonName`、`RangeStart`、`RangeEnd`、`Chunks`、`Notice` |
| PersonsView.xaml（5） | `PersonList`、`PersonName`、`MergeTarget`、`SampleList`、`Notice` |
| SettingsView.xaml（24） | `Notice`、`InputDirectories`、`OutputDirectory`、`Recursive`、`Extensions`、`CompletionPolicy`、`StableSeconds`、`MarkerSuffix`、`AutoProcess`、`DataDirectory`、`ApiBaseUrl`、`Workspace`、`ApiKey`、`KeyStatus`、`AsrModel`、`Concurrency`、`TimeoutSeconds`、`RateRetries`、`FfmpegPath`、`InstallComponent`、`CancelInstall`、`ModelPath`、`MatchThreshold`、`MatchMargin` |
| App.xaml | 无 x:Name；资源键为 `Ink`、`Muted`、`Accent`、`Primary`、`Hint`，另有原生控件隐式样式 |

## 键盘与启动契约

- 源码没有自定义 `InputBindings`、`KeyBinding`、快捷菜单键或 AccessText。文档明确的快捷操作只有 Ctrl/Shift 多选；Tab/Shift+Tab、方向键、Space 等来自 WPF 控件默认行为，需在改版后实际核对焦点可见性和顺序。
- 双击录音/语句各有可聚焦按钮作为等效入口（查看转写/试听选中句），不能只保留双击。
- `--smoke-test` 使用隔离临时目录、内存假 ASR；`--no-tray` 关闭即保存退出；`--data-dir <path>` 指定隔离数据目录。
- 数据根目录规范化后，按 Windows 用户及根目录生成单实例标识；重复实例提示从托盘打开。正常启动会显示窗口并异步初始化，不把模型缺失当成禁止转写的理由。

## 必须保留的异步草稿、选择与刷新机制

| 保护机制 | 源码位置（改版前） | 不能破坏的结果 |
| --- | --- | --- |
| 共同刷新门和 Dispatcher | MainViewModel.cs:26、40–56 | `_refreshGate` 串行刷新；在 UI 线程先 `RefreshStarting` 再替换集合最后 `Refreshed` |
| 录音多选按 ID 恢复 | MainWindow.xaml.cs:18、27–28 | 集合行对象更换后恢复先前选中录音，不凭行序号恢复 |
| 编辑/导航双版本 | RecordingDetailView.xaml.cs:23–41、60–66、103–116 | 保存捕获 RecordingId/UtteranceId/NavigationRevision/EditingRevision；写入后及再读取后均 `IsCurrent`，避免旧操作覆盖新编辑会话 |
| 仅后台刷新快照 | RecordingDetailView.xaml.cs:42–58、121–128 | 后台读取和重新匹配结果核对录音及导航版本；`_refreshingSnapshot` 防重入；不得改成无条件 `LoadAsync` |
| 句子多选/正文/人物选择保留 | RecordingDetailView.xaml.cs:72–87 | `RefreshNames` 保存 ID 集与 Editor，`_populating` 避免程序重建触发选择副作用；RefreshChoices 按人物 ID 恢复 |
| 姓名草稿/合并目标保留 | PersonsView.xaml.cs:14–57 | RefreshStarting 捕获选择/目标、`_refreshing` 跳过行替换事件；仅用户换人物才重新赋姓名 |
| 延迟样本返回核对 | PersonsView.xaml.cs:60–65 | 旧人物的异步结果不得写入新人物样本区 |
| 姓名保存后条件回填 | PersonsView.xaml.cs:69–75 | 仍是原人物且草稿未继续变化时才使用保存后的姓名 |
| 设置草稿不随队列状态回灌 | SettingsView.xaml.cs:18–32 | LoadValues 仅 Connect / 显式调用；后台刷新不覆盖未保存设置 |
| 试听范围身份绑定 | RecordingDetailView.xaml.cs:169–193 | MediaOpened 完成后记录范围键；切换句子、改范围之后注册必须重新核对 |

边界：现有保护针对后台刷新和异步操作完成。主动切换句子、主动“刷新详情”会以当前实现重新灌入或清空编辑器；并没有跨句永久草稿库。本次视觉改版不应将这种现状误写成已支持的全局自动保存。

## 现有测试清单与证据层级

`docs/验收记录.md` 记载此前 Core 58、Voice 20、WPF 冒烟 11 项通过。此轮主协调者已用发布版实际WPF进程重跑原有冒烟；已只读核对 `artifacts/ui-ux/baseline/smoke-report.json`：success=true，2026-11-17T11:06:39Z，11项检查，2次内存ASR请求、外网请求0。同目录含四页及编辑后截图。本审计子任务没有重复启动应用，没有打开真实响应或录音工件；上述Core/Voice数量仍为此前记录，不能当作此轮复跑结果。

### WPF 冒烟（SmokeTestRunner.cs，11 个检查项）

1. 数据目录末尾分隔符不改变单实例标识，保留 Windows 根路径。
2. 主窗口和四页能加载，使用 RenderTargetBitmap 生成截图。
3. 隔离临时设置可保存，不读取/保存真实密钥。
4. 缺模型明确不可用，转写可继续、人物未知。
5. 首扫不发请求，显式确认/入队后完成内存转写。
6. 受控延迟保存：A继续输入、切换B句、切换录音，均保留新草稿、选择和声音范围，A的提交文本正确落库。
7. 受控延迟重新匹配：切换B句/切换录音后保留新草稿、选择、范围。
8. 后台状态刷新保留未保存姓名、合并目标、正文和设置草稿；随后姓名保存成功。
9. 正文、人工人物归属、改名、锁定与重新匹配后持久化。
10. TXT/Markdown/SRT/JSON有内容，本地操作不增加 ASR 请求。
11. 暂停/恢复可用。

SmokeVoiceService 通过 TaskCompletionSource 和 Interlocked 注入延迟，不能改成阻塞 Dispatcher 的延迟或真实网络。

### Core 测试文件与覆盖行为

| 文件 | 现有测试行为 |
| --- | --- |
| AgentRecoveryTests.cs | 扫描不发送及完成片段/人工编辑复用；增长文件单候选；相同内容合并来源；完成后自动导出及本地编辑刷新；仅新文件自动发送；稳定等待资格重启保留；离线发现/重启不发送初始历史；新输入目录历史不自动上传；已发源版本变化需显式确认；在途无响应转不确定；已保存响应离线解析；401/403/400/429有界策略；超时不确定/源变更停止；退出取消在途并持久不确定；响应落盘失败禁止普通重试；按已知说话人聚合且不盲匹配未知；人物合并/删除更新锁定引用且不发ASR |
| ConcurrentUtteranceTests.cs | 延迟匹配不能覆盖后续人工正文/锁定；多连接并发正文/身份更新均保留；匹配与引用变更仅修改各自字段 |
| RepositoryTests.cs | 去重和人工判断重开保留；迁移失败回滚备份；片段/检查点原子；正文修订历史独立；迟到汇总不能回退完成状态；空等待候选合并保留双来源；已有片段/请求历史候选保留 |
| SettingsTests.cs | 设置往返及凭证受保护；默认目录归属 LocalApplicationData |
| RecordingIntakeTests.cs | 稳定窗随增长重置/拒绝写占用；严格信号及快照绑定版本；排除输出/缓存/空文件/其他后缀 |
| PathPolicyTests.cs | 祖先 junction 解析现有与未来子路径并排除缓存；磁盘根保留分隔符 |
| AudioServiceTests.cs | 四组边界分片样本逐个保留；拒绝空 PCM；合规 PCM 精确复用无需 FFmpeg |
| AsrPolicyTests.cs | 原生非流式单声道 WAV 请求与运行时凭证；反射凭证/音频负载在落盘导出前脱敏 |
| AsrParserTests.cs | 说话人分组/全局偏移；未知说话人/无效时间；无句对齐正文保留；句正文优先、空格/未覆盖字词保留；缺词文本保持整句未知；说话人切换不丢标点空格；原句/词信息保留；缺词说话人继承句说话人；重叠排除；非数字/极值时间无效且不丢正文 |
| ExportServiceTests.cs | SRT小时格式、跳过未知对齐，JSON保留编辑 |

### Voice 测试文件与覆盖行为

| 文件 | 现有测试行为 |
| --- | --- |
| VoiceMatcherTests.cs | 零值/非有限向量拒绝；样本和均值归一；绝对阈值；分差/单人策略；模型/预处理版本隔离；每人物排名一次及维度不符拒绝 |
| VoiceProfileTests.cs | 人物持久化/改名/合并/删除/历史；读声音前需人工确认；在线一致备份及样本目录；改名前后历史 |
| VoiceQualityTests.cs | 离散范围精确连接且保留来源时间；最长60秒且范围对应实际复制；WAV逐位往返及截断拒绝 |
| ModelAvailabilityTests.cs | 指定缺模型不可用且不匹配；损坏模型在原生加载前拒绝；未知/重叠/过短/静音质量拒绝 |
| RealModelSmokeTests.cs | 缺原生模型受控错误；固定模型/CPU运行时加载；显式音频有限单位向量；匿名样本持久化/备份/合并/删除/留出对照；真实模型/真实音频用条件 Fact，不能默认为本次均已执行 |

## 改版验收最小集

构建成功；隔离 `--smoke-test` 11项通过；54个原始命名契约和所有按钮/事件存在；四页初始/有数据/错误状态可用；Ctrl/Shift多选和Tab焦点可用；最小窗口及正常窗口无关键操作截断；不得增加云端请求或改变设置/队列/人物/导出语义。涉及系统高对比、Narrator、150%/200%显示缩放的结论需另有运行证据。
