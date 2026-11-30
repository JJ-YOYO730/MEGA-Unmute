# Meeting Audio Agent Implementation Plan

> **For agentic workers:** REQUIRED: Use superpowers:subagent-driven-development (if subagents available) or superpowers:executing-plans to implement this plan. Steps use checkbox (`- [ ]`) syntax for tracking.

**实施状态（2026-11-17）：** 0.1.0 功能、安装版与便携版已完成；最终 Release 78 项测试及实际 WPF 11 项检查通过。真人身份效果、目标机器及设备现场项目见 `docs/验收记录.md`。

**Goal:** 交付独立的 Windows 中文录音助理，完成目录接入、4 分钟转写、本地跨录音人物识别、人工纠错和导出。

**Architecture:** .NET 10 WPF 主程序组合 Core 队列与存储、Voice 本地人物服务。SQLite 记录事实与人工判断，FFmpeg 处理只读音频快照，DashScope 按片上传。App 通过 AgentEngine 和 Core.Contracts 操作后台模块，所有长任务均支持取消并保持 UI 响应。

**Tech Stack:** .NET 10、WPF、Microsoft.Data.Sqlite、DPAPI CurrentUser、FFmpeg、HttpClient、org.k2fsa.sherpa.onnx 2.0.1 及 Windows x64 runtime、CAM++ ONNX、xUnit。

---

设计依据：`docs/superpowers/specs/2026-11-17-independent-meeting-agent-design.md`（用户已确认，2026-11-17）。
执行使用 @superpowers:subagent-driven-development；完成声明使用 @superpowers:verification-before-completion。
用户已授权实施；无需再次询问是否开始。实施与独立审阅分开，审阅结果由 root 汇总并处理。

## Chunk 1: 边界、文件与共享契约

### Task 1: 锁定所有权与项目骨架（root）

**Files:**
- Create: `MeetingAudioAgent.sln`、`Directory.Build.props`、`global.json`、`.gitignore`、`README.md`。
- Create: `src/MeetingAudioAgent.Core/MeetingAudioAgent.Core.csproj`、`src/MeetingAudioAgent.Voice/MeetingAudioAgent.Voice.csproj`、`src/MeetingAudioAgent.App/MeetingAudioAgent.App.csproj`。
- Create: `tests/MeetingAudioAgent.Tests/MeetingAudioAgent.Tests.csproj`、`tests/MeetingAudioAgent.Voice.Tests/MeetingAudioAgent.Voice.Tests.csproj`。
- Create: `scripts/publish.ps1`、`packaging/installer.iss`、`THIRD-PARTY-NOTICES.md`、`docs/使用说明.md`、`docs/验收记录.md`。

- [ ] 确认可用 .NET 10 SDK；固定实际 SDK 版本并建立解决方案引用，Core 不引用 WPF 或 Voice。
- [ ] 三个执行 lane 并行：Core 拥有 `src/MeetingAudioAgent.Core/**` 和 `tests/MeetingAudioAgent.Tests/**`；Voice 拥有 `src/MeetingAudioAgent.Voice/**` 和 `tests/MeetingAudioAgent.Voice.Tests/**`；App 拥有 `src/MeetingAudioAgent.App/**`。
- [ ] root 拥有解决方案、构建环境、发布文件与集成；任何共享契约变更先通知相关 lane，其他 lane 不覆盖所有者文件。
- [ ] 执行 `dotnet build MeetingAudioAgent.sln`；预期项目骨架构建成功，依赖缺失时先修复环境再进入集成。
- [ ] 不访问或修改任何 MeetingRecorder 文件；本项目仅消费用户选择的现有录音文件，不上传整个历史库。

### Task 2: 共享类型与 API（Core 先交付，三个 lane 同步）

**Files:** 首先 Create `src/MeetingAudioAgent.Core/Contracts.cs`；随后 Create `Domain/Models.cs`、`Domain/States.cs`、`AgentEngine.cs`。

- [ ] 定义持久实体：Recording、SourceVersion、Chunk、Attempt、Utterance、IdentityChange；均有稳定 ID。Voice 自管 `voices.db` 中的 Person/VoiceSample 与迁移版本，不与 Core 主库迁移冲突。
- [ ] 所有句词时间统一为 `long? StartMs/EndMs`；Chunk 使用 `long StartSample/SampleCount` 和 `int SampleRate`；未知时间保持 null。
- [ ] Utterance 分开保存 `OriginalText/EditedText`、`RawSpeakerId`、`SuggestedPersonId/ManualPersonId`、`IdentitySource`、`IsLocked`；显示文本取编辑值，否则取原文。
- [ ] 先落盘以下完整最小契约并通知 Voice/App；Core 不引用 Voice。`TimeRange` 采用分片内毫秒，只有两端有效且满足质量要求的区间才能用于声音分析。

```csharp
namespace MeetingAudioAgent.Core.Contracts;
public sealed record TimeRange(long? StartMs, long? EndMs, bool IsOverlapping = false);
public sealed record VoiceStatus(bool Available, string Message, string? ModelVersion);
public sealed record PersonProfile(Guid Id, string Name, int SampleCount, string? ModelVersion);
public sealed record VoiceSampleInfo(Guid Id, Guid PersonId, Guid RecordingId,
    string AudioPath, IReadOnlyList<TimeRange> Ranges, string ModelVersion,
    string PreprocessingVersion, DateTimeOffset CreatedAt);
public sealed record VoiceMatchRequest(Guid RecordingId, Guid ChunkId, string WavPath,
    string SpeakerScopeKey, IReadOnlyList<TimeRange> Ranges);
public sealed record VoiceMatchResult(Guid? PersonId, float? BestScore,
    float? SecondScore, string Reason);
public sealed record VoiceEnrollmentRequest(Guid PersonId, Guid RecordingId,
    Guid ChunkId, string WavPath, IReadOnlyList<TimeRange> Ranges, bool UserConfirmed);
public interface IVoiceService
{
    Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default);
    Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default);
    Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default);
    Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default);
    Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default);
    Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default);
    Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default);
    Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default);
    Task DeletePersonAsync(Guid personId, CancellationToken ct = default);
    Task BackupAsync(string destinationPath, CancellationToken ct = default);
}
```

- [ ] Engine 将同一 `(录音、分片、raw speaker)` 的多个清楚发言区间组成一次 MatchAsync；Voice 拼接可靠区间提取向量，避免逐词匹配。缺失 speaker 不能被合并成同一人物组。
- [ ] Voice 返回本地建议，Core 映射到该组语句；人物重命名通过 ID 查询，合并/删除后由 Engine 显式更新主库引用并保留变更历史。
- [ ] App 用 `new LocalVoiceService(paths, settings)` 创建服务并注入 Engine；Voice 只依赖 Core.Contracts，管理声音数据库和样本副本。注册未确认、重叠或质量不合格时返回明确错误。
- [ ] `AgentEngine` 构造注入 settings/store/audio/asr/voice；公开 `InitializeAsync`、`GetRecordingsAsync`、`GetTranscriptAsync`、`ScanAsync`、`EnqueueAsync`、`Pause`、`Resume`、`RetryChunkAsync`、`ResolveUncertainAsync`、`UpdateTextAsync`、`AssignPersonAsync`、`RematchAsync`、`ExportAsync`。
- [ ] 定义 `RecordingSummary`、`TranscriptDocument`、`ChunkSummary`、`AgentStateChangedEventArgs`；Engine 的 `StateChanged` 事件只通知变化，App 再查询最新快照并切回 UI 线程。
- [ ] `EnqueueAsync` 只接收用户选择的 RecordingId；`ResolveUncertainAsync(chunkId, resend)` 只有 resend 为真才能新建请求；AssignPerson 显式携带语句 ID 集合及 lock 标志。
- [ ] 禁止把本次真实 key、host、音频 Base64 写入代码、计划、fixture 或日志；测试终端用 `.invalid` 与内存 HttpMessageHandler。

## Chunk 2: Core lane

### Task 3: 本机配置、凭据和 SQLite

**Files:** Create `src/MeetingAudioAgent.Core/Settings/AppSettings.cs`、`Settings/SettingsService.cs`、`Settings/AppPaths.cs`、`Storage/SqliteRepository.cs`、`Storage/Schema.cs`。
**Test:** Create `tests/MeetingAudioAgent.Tests/SettingsTests.cs`、`RepositoryTests.cs`。

- [ ] 先写失败测试：设置往返、Windows 用户路径、凭据文件不含明文、迁移失败回滚、同 hash/config/chunk 唯一约束、人物引用与锁定持久化。
- [ ] 执行 `dotnet test tests/MeetingAudioAgent.Tests --filter "SettingsTests|RepositoryTests"`；预期新增行为尚未实现而失败。
- [ ] 将工作数据放入当前用户 LocalApplicationData；非敏感设置保存目录、完成策略、ASR 终端/工作空间、重试策略、模型路径与阈值。
- [ ] 凭据以 DPAPI CurrentUser 单独保护；导出配置与诊断只输出白名单元数据，不序列化凭据、鉴权头或请求正文。
- [ ] 建立实体表、唯一索引、事务迁移和升级前可恢复备份；记录 sources、原始响应路径/哈希、人工改动历史。主库仅保留声音人物 ID 引用，不拥有 voices.db schema。
- [ ] 重跑上述测试，预期全部通过；按本任务文件提交一次可构建变更。

### Task 4: 稳定接入与源版本保护

**Files:** Create `src/MeetingAudioAgent.Core/Intake/RecordingIntake.cs`、`Intake/PathPolicy.cs`、`Intake/SourceSnapshot.cs`。
**Test:** Create `tests/MeetingAudioAgent.Tests/RecordingIntakeTests.cs`。

- [ ] 先写失败测试：增长/0 字节/写占用拒绝接入、稳定期可控时钟、严格模式无信号等待、信号绑定版本、源替换失效、重复归档合并、输出和缓存排除。
- [ ] 执行 `dotnet test tests/MeetingAudioAgent.Tests --filter RecordingIntakeTests`；预期新场景失败。
- [ ] 实现文件事件触发检查与周期补扫；自动模式默认稳定 120 秒并检查写占用，设置明确该来源须持续持有写句柄。
- [ ] 严格模式支持人工“录音已完成”及完成标记/Ready 约定；完成信号绑定该文件的身份、大小、修改时间与内容版本。
- [ ] 规范化 Windows 路径并处理目录联接实际目标；从扫描排除输出、缓存、临时文件，即使输出位于输入目录内。
- [ ] 只读复制快照并计算 SHA-256，复制前后和每片发送前核验源版本；失败撤销未发旧任务。
- [ ] 已发请求的源版本改变时保留 attempt/结果、停止剩余发送；新内容建立独立版本，等待用户确认入队。
- [ ] 重跑接入测试，预期通过；验证源文件哈希、大小、修改时间未被本程序改写并提交。

### Task 5: 样本精确音频处理与导出

**Files:** Create `src/MeetingAudioAgent.Core/Audio/AudioService.cs`、`Audio/WavePcm.cs`、`Export/ExportService.cs`。
**Test:** Create `tests/MeetingAudioAgent.Tests/AudioServiceTests.cs`、`ExportServiceTests.cs`。

- [ ] 用程序生成无隐私 PCM fixture，先写覆盖 0/短音频/240 秒边界/240 秒加一采样点/长末片的失败测试。
- [ ] 运行 `dotnet test tests/MeetingAudioAgent.Tests --filter "AudioServiceTests|ExportServiceTests"`；预期新行为失败。
- [ ] FFmpeg 仅把快照转换一次为 16kHz、16-bit、mono PCM WAV；随后按最多 3,840,000 样本切割 WAV，避免逐段有损重编码与浮点累计偏移。
- [ ] 保存每片样本起点、样本数、哈希、实际时长与预处理版本；测试拼接全部分片 PCM 与完整处理副本逐字节相同。
- [ ] 上传前验证 WAV 头、采样率、声道、长度、可解码性与接口大小限制；外部进程失败保留可诊断原因且支持取消。
- [ ] TXT/Markdown/SRT/JSON 采用原子写入；SRT 跳过无有效时间范围的语句并返回提示，JSON 保留原始/修订与身份来源。
- [ ] 测试跨分片全局时间、小时以上 SRT 格式、人物改名重新导出、部分完成导出；重跑测试并提交。

### Task 6: DashScope 适配与可靠队列

**Files:** Create `src/MeetingAudioAgent.Core/Asr/DashScopeClient.cs`、`Asr/AsrResponseParser.cs`、`Asr/AsrErrorPolicy.cs`；Implement `src/MeetingAudioAgent.Core/AgentEngine.cs`。
**Test:** Create `tests/MeetingAudioAgent.Tests/AsrParserTests.cs`、`AsrPolicyTests.cs`、`AgentRecoveryTests.cs`。

- [ ] 先写响应 fixture：sentences 数组、sentence 单体、额外包装、null/空 speaker、缺失/越界/倒序时间、文本有而说话人无、未知附加字段。
- [ ] 用内存 handler 写失败测试：401/403 暂停、429 有界退避与 Retry-After、400 停止、超时/断网结果不确定、禁跨主机重定向。
- [ ] 执行 `dotnet test tests/MeetingAudioAgent.Tests --filter "AsrParserTests|AsrPolicyTests|AgentRecoveryTests"`；预期未实现处失败。
- [ ] 按官方原生非流式接口构造单声道 Base64 WAV 请求；模型默认 qwen-audio-3.1-asr-flash，启用 speaker_diarization_enabled，key 只运行时读取。
- [ ] 保存每片原始响应、request id、usage、HTTP、开始/结束时间和解析版本；解析结果区分有效文本与有效说话人，不伪造句词时间。
- [ ] Engine 默认并发 1、上限 2；暂停停止领新任务，已发请求继续收结果；配置变化生成新的处理配置版本。
- [ ] 发送前事务创建 attempt；响应写临时文件并原子替换后提交 checkpoint；已有完整响应优先恢复解析，无响应在途项变为结果不确定。
- [ ] 在关键断点模拟崩溃：已排队、已写在途、响应已落盘而未提交、已完成；重启只复用已确认结果，不自动重发不确定请求。
- [ ] 失败片重试新建 attempt 且保留原记录；本地编辑、改名、人工归属及重新匹配不得增加 HttpMessageHandler 发送次数。
- [ ] 重跑 Core 全套测试 `dotnet test tests/MeetingAudioAgent.Tests`，预期通过；记录暂缺真实接口验证项并提交。

## Chunk 3: Voice lane

### Task 7: 本地真实向量与人物管理

**Files:** Create `src/MeetingAudioAgent.Voice/LocalVoiceService.cs`、`VoiceRepository.cs`、`CampPlusExtractor.cs`、`VoiceMatcher.cs`、`ModelManifest.cs`、`VoiceQuality.cs`。
**Test:** Create `tests/MeetingAudioAgent.Voice.Tests/VoiceMatcherTests.cs`、`VoiceProfileTests.cs`、`ModelAvailabilityTests.cs`。

- [ ] 先写失败测试：归一化/零向量拒绝、中心向量归一化、绝对阈值、第二名分差、模型版本隔离、未确认注册拒绝、模型缺失可用性提示。
- [ ] 执行 `dotnet test tests/MeetingAudioAgent.Voice.Tests`；预期算法与接口实现缺失而失败。
- [ ] 按官方 C# 示例验证 NuGet 2.0.1 和匹配 win-x64 runtime；只用真实 CAM++ 预训练 ONNX 提取向量，不用随机向量代替模型。SDK/FFmpeg/模型由 root 准备，各 lane 不安装系统工具。
- [ ] 固定模型文件名/版本/来源/SHA-256 清单，支持路径配置与离线导入校验；无模型返回 Available=false 和“本地人物模型未安装”，转写继续。
- [ ] 从可靠单人时间区间抽取处理副本波形；重叠、过短、噪声或无法确认归属时返回未知及原因。
- [ ] 人工确认注册后持久化音频区间、模型/预处理版本、质量与向量；一个人物支持多样本和可重复计算的中心向量。
- [ ] 自行计算最高分、第二名和分差，仅同版本空间比较；通过双门槛才产生“推测”，否则保持未知并保留可解释原因。
- [ ] 实现改名、合并、删除样本/人物和声音资料备份；合并与删除保留历史，重新匹配不得覆盖 IsLocked 人工判断。
- [ ] 算法测试可用明确给定的单位向量验证数学，但 production 与模型冒烟必须调用真实 extractor；记录无模型/真实模型两种结果并提交。

### Task 8: Voice 集成与效果记录（Voice + root）

**Files:** Modify `tests/MeetingAudioAgent.Voice.Tests/ModelAvailabilityTests.cs`；Create `docs/人物识别验证.md`（root 汇总）。

- [ ] 用明确获选的小样本创建至少两位已确认人物与陌生人；登记训练区间与留出录音，避免同区间既注册又验收。
- [ ] 记录真实模型版本、阈值、混淆、未知、耗时和资源；阈值未经实测前标为可配置工程初值，不承诺准确率。
- [ ] 验证同号 speaker 在不同 chunk 不直接合并；无可靠时间戳时文字仍保留且声音身份未知。
- [ ] 检查人物修改只产生本地数据库变动，ASR 请求数保持不变；root 将证据纳入验收记录。

## Chunk 4: App lane

### Task 9: 中文桌面主流程

**Files:** Create `src/MeetingAudioAgent.App/App.xaml`、`App.xaml.cs`、`MainWindow.xaml`、`MainWindow.xaml.cs`、`ViewModels/MainViewModel.cs`、`Views/RecordingDetailView.xaml`、`Views/PersonsView.xaml`、`Views/SettingsView.xaml`。

- [ ] 先定义组合根与可替换 services，App 引用 Core 和 Voice；启动 InitializeAsync，订阅 StateChanged 时用 Dispatcher 更新视图。
- [ ] 设置页提供输入/输出目录、递归/后缀、自动/严格接入策略、HTTPS 终端/工作空间、个人 key、模型位置、并发与阈值；保存 key 后控件不回显明文。
- [ ] 本地扫描显示候选、时长统计中、重复组、增长中/待确认与读取失败；历史批量选择后调用 EnqueueAsync，首次扫描不自动上传。
- [ ] 录音列表展示排队/切片/转写/识别/完成/部分完成/失败/结果不确定；提供暂停恢复、错误查看和失败片重试。
- [ ] 不确定请求展示可能已产生费用及“保留现状/重新发送”决定；只有显式重发调用 ResolveUncertainAsync(..., true)。
- [ ] 详情按全局时间展示文本和未知/推测/已确认人物；支持原录音/快照试听、文本编辑、明确范围人物分配、锁定、清晰区间注册及导出。
- [ ] 人物页支持样本试听、来源、模型版本、改名、合并、删除与备份；模型缺失明确显示并允许转写流程继续。
- [ ] 托盘提供打开、暂停/恢复和退出；关闭窗口保留后台行为，退出保存进度并正确释放媒体、句柄与后台任务。

### Task 10: 无外部 API 的启动冒烟

**Files:** Create `src/MeetingAudioAgent.App/SmokeTestRunner.cs`；Modify `src/MeetingAudioAgent.App/App.xaml.cs`。

- [ ] 实现 `--smoke-test`：独立临时数据目录、内存 ASR、无真实 key；创建短 WAV、加载各页/视图模型、执行本地编辑导出并正常退出。
- [ ] 无模型冒烟断言状态为“未安装/未知”，不产生虚构识别；不访问用户历史目录，不触发外部请求。
- [ ] root 执行 `dotnet run --project src/MeetingAudioAgent.App -- --smoke-test`，预期退出码 0 且输出可定位的冒烟结果文件。
- [ ] root 真实 UI 检查目录选择、密钥保存、任务状态、试听、人物范围、托盘与错误显示；修复绑定/线程问题后由 App lane 提交。

## Chunk 5: root 集成、发布与独立验收

### Task 11: 构建、真实接口与交付

**Files:** Modify `scripts/publish.ps1`、`packaging/installer.iss`、`README.md`、`docs/使用说明.md`、`docs/验收记录.md`、`THIRD-PARTY-NOTICES.md`。

- [ ] 集成三个 lane，执行 `dotnet build MeetingAudioAgent.sln -c Release` 与 `dotnet test MeetingAudioAgent.sln -c Release`；预期构建和所有必要测试通过。
- [ ] 仅用用户选定样例和每位用户运行时配置的凭据进行一次真实单声道 API 验证；记录脱敏的结构/时间戳/speaker/用量/request id，不记录 key/host。
- [ ] 若接口实际结构不同，先保留响应并修正解析 fixture；不通过反复重传整段历史录音调试。
- [ ] 打包固定 FFmpeg 与真实模型，核对文件 SHA-256、NuGet/native runtime 版本、FFmpeg 构建选项和许可；缺少可分发资源时写明实际交付限制。
- [ ] 执行 `dotnet publish src/MeetingAudioAgent.App -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64`，生成便携 ZIP 与安装包。
- [ ] 检查发布物包含 native runtime/音频工具/许可/模型清单；在无 SDK 环境启动安装版与便携版，移动机器后要求重新配置个人 key。
- [ ] 执行发布物 `MeetingAudioAgent.App.exe --smoke-test`；验证持久队列重启、源增长、部分失败、锁定纠错、模型缺失和配置导出无敏感内容。
- [ ] 委派独立 reviewer/verifier 按确认设计检查代码与验收证据；修复可复现问题后复验，不能由作者在同一上下文自行批准。
- [ ] 最终列明已实现、测试证据、真实接口/人物效果结果、尚未验证项和输出路径；没有真实测试证据的项目不得写成已通过。

