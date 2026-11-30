# 现有架构与纪要接入点

本次仅检查仓库源码；没有读取用户数据库、配置文件、凭据或调用网络接口。实际仓库根目录为当前项目目录，解决方案为 `MeetingAudioAgent.sln`。以下定位基于修改前源码。

## 可直接用于分工的结论

1. 新建独立 `MeetingMinutesCoordinator`，在 `AppServices` 中组装、启动和释放；协调器订阅 `AgentEngine.StateChanged` 只发送本地唤醒信号，实际扫描、持久化、网络调用在自己的后台循环中执行。页面刷新只能读取结果。
2. 自动候选条件为：`Recording.State == Completed`、分片数量大于 0、所有分片为 `Completed`、有非空有效转写文字。不能把某一片完成、部分完成或导出成功当作整场完成。
3. 分片按 `Chunk.Index`、语句按 `Utterance.Index` 排序。输入使用 `Utterance.DisplayText`，同时保留稳定语句 ID、相对时间、说话人来源，供结果引用和回溯。
4. 当前没有可靠的会议日历时间。只持久化了源文件最后写入时间；它不能直接宣称为会议开始时间或用来无提示归入“今日会议”。必须新增带来源/可信度的时间元数据，并为未知时间提供可见分组。
5. 纪要 API 必须有单独的端点、模型、超时和 DPAPI 凭据路径；不改现有 ASR `ProcessingConfig`/哈希，也不共用 `credential.dpapi`。
6. 最终选择独立 `meetings.db`，由 `MeetingMinutesRepository.Initialize` 管理其 version 1；现有 `agent.db` 保持 version 3，旧版 ASR 可继续打开它。纪要不修改原录音/人物/尝试表。

## 现有标识和排序

| 对象 | 稳定标识 / 去重 | 排序 / 注意事项 |
| --- | --- | --- |
| Recording | 随机 Guid；数据库对非空 `(hash, config)` 唯一 | `GetRecordings()` 没有 `ORDER BY`，不能用返回顺序表达时间线 |
| SourceVersion | 随机 Guid；录音可有多个来源；版本由路径、大小、最后写入、文件身份及可选 SHA256 比较 | 没有 sources 排序，多个重复来源的“首条”不代表最早会议时间 |
| Chunk | 随机 Guid；`UNIQUE(recording_id, config, ordinal)` | `GetChunks()` 按 `ordinal`；全库读取只保证分片序号，跨录音不保证全局稳定顺序 |
| Attempt | 随机 Guid；`UNIQUE(chunk_id, number)` | 按 attempt number，记录请求/响应/不确定状态 |
| Utterance | parser 首次解析时随机 Guid；`UNIQUE(chunk_id, ordinal)` | 仓储 `GetUtterances()` 按 rowid；`AgentEngine.GetTranscriptAsync()` 再按 chunk index、utterance index 排序 |
| TextChange / IdentityChange | 每次变更独立 Guid | 变更审计，不能把变更时间当会议时间 |

定位：`Core/Domain/Models.cs:3–21`，`Core/Storage/SqliteRepository.cs:20–29,60,86–93`，`Core/AgentEngine.cs:61–64`。

`Recording.ConfigVersion` 来自 ASR 端点、workspace、model、预处理版本的 JSON SHA256 前 24 位。新纪要模型配置不得写入此 hash，否则会让已转写录音被视为新的 ASR 配置。当前内容重复录音会合并到相同 Recording ID，并追加来源。

## 完成和恢复行为

`AcceptResponseAsync` 先落语句和 attempt，再执行本地人物匹配，随后保存 `Chunk.Completed`，最后 `RefreshRecordingState`。聚合状态优先级为源变更、不确定、全部完成、仍转写、部分完成、失败；空分片列表不改为完成。逐片完成都会发 `StateChanged`，它不是“纪要应立刻调用”的唯一信号。

`InitializeAsync` 会恢复有完整本地响应的 attempt；没有完整响应的在途请求变为 `Uncertain`，不会自动重发。`Preprocessing` 会回到 `Queued`。启动时对已完成录音扫描一次，可弥补应用在完成事件与入队之间退出的空隙。

定位：`Core/AgentEngine.cs:41–53,220–238,263–279`，`Core/Storage/SqliteRepository.cs:167–182`。

纪要需复用这种语义：网络发送前持久化请求 attempt；发送后断线或退出导致结果不明时保留 `Uncertain`，重启不能直接变成 Pending 自动再计费。收到完整响应并持久化后，解析失败可本地重解析，不应再调用服务。

## 会议时间实际可获得什么

- `SourceVersion.LastWriteUtc`：通过 Windows 文件句柄读取 `FILETIME Write`。获取了 Creation/Access 字段结构，但没有返回或持久化。文件复制、重编码或更改文件时间均可改变它。
- `DurationMs`：预处理后分片样本数累计，表示音频时长，不能反推可靠会议开始时间。
- `Utterance.StartMs/EndMs`：ASR 相对整段录音的时间；缺失、倒序或越界时为 null，`TimingWarning` 保留原因。
- `Attempt.StartedAt/EndedAt`：转写请求时间，可能在会议结束很久以后。
- 文件名：目前只显示 `Path.GetFileName`，没有会议时间解析或可靠性标注。
- 未有：录音开始/结束日历时间、首次发现时间、用户确认的会议日期、时区、会议 ID、音频标签/嵌入创建时间。

定位：`Core/Intake/SourceSnapshot.cs:9–18`，`Core/Intake/RecordingIntake.cs:9–38`，`Core/Audio/AudioService.cs:31–34`，`Core/Asr/AsrResponseParser.cs:91–98`。

建议新增 `MeetingTimeMetadata(RecordingId, StartUtc?, EndUtc?, Source, Confidence, ZoneId?, UpdatedAtUtc)`。可识别但未经确认的文件名时间只能标记为“文件名推测”；最后修改时间只能显示为“文件时间”。如果业务选择用它做日期分组，分组标签必须说明依据，未知时间不能静默归到转写当日。

## SQLite 行为和新增存储约束

当前每次操作独立创建连接，`Pooling=false`，`busy_timeout=15000`，打开外键。写操作有仓储实例级 `lock(gate)`。普通读取无 gate，跨多次读取不构成一致快照。`SavePreparedChunks`、批量语句保存等有事务；人工文字/人物变更、聚合录音状态使用 `BEGIN IMMEDIATE`，能跨仓储实例串行化读改写。

当前 schema version 为 3，启动拒绝较新版本；迁移前若已有任意表，会用 SQLite Backup API 生成带时间戳备份，再在事务内 `CREATE ... IF NOT EXISTS` 并设置 `user_version=3`。没有启用 WAL。应用另外按规范化 DataRoot+用户名建立命名 Mutex，限制同一数据目录同用户单实例，但测试和额外仓储实例仍需要数据库唯一约束和事务。

定位：`Core/Storage/SqliteRepository.cs:12–31,59,66–81,130–162`，`App/App.xaml.cs:24–30,39–40`。

纪要仓储建议提供：

```csharp
IReadOnlyList<MeetingTranscriptSnapshot> GetCompletedTranscriptSnapshots();
MeetingMinutesJob EnsureJob(MeetingTranscriptSnapshot input, MinutesConfigSnapshot config);
MeetingMinutesJob? TryClaimNextJob(DateTimeOffset nowUtc);
void SaveAttempt(MinutesAttempt attempt);
void SavePartResult(MinutesPartResult part);
void CompleteJob(Guid jobId, MeetingMinutesResult result);
void FailJob(Guid jobId, MinutesJobState state, string error);
IReadOnlyList<MeetingMinutesRecord> GetMinutes();
```

`GetCompletedTranscriptSnapshots` 应在一个读事务里取录音、分片、语句、时间元数据后排序，避免多个读取看到中途编辑状态。人物名称来自独立 `voices.db`，若用于正文，可在协调层补齐并纳入 fingerprint，或只以人物 ID/展示名称快照存入输入。

job 唯一键建议为 `(recording_id, transcript_fingerprint, minutes_config_fingerprint, prompt_version)`。fingerprint 使用按序序列化的有效文字和实际投入 prompt 的说话人/时间字段，而不是文件名、处理当日或不稳定 rowid。结果与入参快照不可分离。job claim 和完成更新使用事务及状态条件更新；网络 await 不得占用 SQLite 事务或 gate。

## DPAPI 与配置复用

`SettingsService.SaveApiKey` 使用 `ProtectedData.Protect(UTF8(trimmedKey), null, CurrentUser)`，通过 `AtomicFile.WriteAllBytes` 原子保存；Load 解密，Delete 删除文件，Has 仅检查文件存在。此模式可复用到单独 `text-credential.dpapi`，公开 `SaveTextApiKey`/`LoadTextApiKey`/`DeleteTextApiKey`/`HasTextApiKey`。不要从 JSON 序列化密钥，不要在报错或原始响应里回显它。

`AppSettings` 目前为共享可变对象。ASR 在录音 `ProcessingConfigJson` 中保存端点、模型、workspace 快照，但超时等仍读取实时设置。纪要应在 job 创建时保存非秘密的配置快照及版本，执行时读取独立 DPAPI key。设置页面保存时不要顺便覆盖或删除 ASR 密钥。

定位：`Core/Settings/SettingsService.cs:7–12`，`Core/Settings/AppPaths.cs:5–18`，`Core/Settings/AppSettings.cs:5–32`。

## 生命周期和最窄挂接点

`AppServices` 当前组装 Voice、ASR 和 Engine；MainWindow.InitializeAsync 调用 Engine.InitializeAsync；MainViewModel 订阅引擎状态，在 Dispatcher 内刷新列表。新增服务应由 AppServices 暴露 `InitializeAsync`：先初始化 Engine，再初始化 MinutesCoordinator。MainWindow 可调用组合初始化方法，但不要按所选录音或页面刷新发 text API。

推荐协调器构造依赖：`SqliteRepository`/纪要仓储、`AppSettings`、独立 `ITextMinutesClient`、可选 `TimeProvider`。订阅引擎后一次启动扫描；运行中事件只令一个容量为 1 的本地信号可读，定时扫描用于恢复遗漏；内部串行 worker 认领持久化 job。退出时先取消协调器/等待在途结果保存，再释放它和客户端；事件解除订阅。设置变更唤醒可以是显式 `NotifySettingsChanged()`，无需 UI 调用生成 API。

定位：`App/AppServices.cs:11–31`，`App/MainWindow.xaml.cs:23–40`，`App/ViewModels/MainViewModel.cs:27–55`。

独立客户端最小边界建议：

```csharp
public interface ITextMinutesClient
{
    Task<TextCompletionResponse> CompleteAsync(TextCompletionRequest request,
        CancellationToken ct = default);
}
```

请求 DTO 必须携带 config snapshot、prompt、输入/输出预算和阶段；响应携带 HTTP 状态、脱敏 raw body、request id、usage、完整结束标识。协调器决定分段/汇总，客户端不读 UI、不组装业务日期。不要依赖 text API 与 ASR 的模型、路径、额度或错误状态互相通用。

## 长文本和待验证风险

1. 不能用固定 `Substring` 丢掉尾部。按语句边界分段，每段保存结果，最后合并；单个超长语句也要覆盖全部内容。保存阶段、part index、part fingerprint 和结果，重启后只做缺失阶段。
2. 人工编辑文字、人物更名/合并会改变有效纪要输入；必须显式定义“保留旧结果并产生新版本”或“标记过期等待重生成”，不能让旧结果冒充当前全文结果。
3. 当前 `GetTranscriptAsync` 同时读取多次数据库及 voice，适合显示，不能直接作为强一致 job 生成快照。
4. 相对时间缺失时不能为模型伪造时间戳；人物 `Suggested` 与 `Manual` 应在输入中区分，不能把声音推测包装成已确认姓名。
5. ASR 不确定、配置错误、暂停与纪要错误应独立；纪要失败不得把 `Recording.Completed` 改成失败，也不应暂停 ASR 队列。
6. 明确区分“已有完成录音自动补生成”和“仅之后完成录音自动生成”的产品策略；防重唯一键可保证重复刷新不重复调用，但不能代替首次启用的范围选择。

## 已落实的协调层

- `Core/Meetings/MeetingModels.cs`：页面可用摘要、详情、版本、待确认项与日看板；原录音状态、部分产物、过期状态、候选版本、真实阶段分别表示。
- `Core/Meetings/Storage/MeetingMinutesRepository.cs`：独立数据库、事务认领、唯一作业、历史版本、确认状态、日缓存；没有把长网络等待放进数据库事务。
- `Core/Meetings/Storage/DurableGenerationCheckpoint.cs`：请求前持久化、完整响应缓存、不确定停止、局部失效；手动重试复用其他有效步骤。
- `Core/Meetings/MeetingMinutesCoordinator.cs`：先初始化并导入历史、后启动 ASR；历史已完成默认待整理，历史未完成/之后新完成才按自动开关处理；设置从关闭变为开启不会补跑已完成历史。
- `Core/Storage/SqliteRepository.cs` 与 `Core/AgentEngine.cs`：仅新增一致的只读录音快照接口；原 ASR/音频/人物处理逻辑保持原入口。

生命周期必须为 `Coordinator.InitializeAsync()` 后 `Engine.InitializeAsync()`；退出时先释放 Coordinator，后释放 Engine。页面 GetDay/GetMeeting 和日期切换只读。首次产物成为 current；后续产物均为 candidate，用户显式采用后更新今日重点的来源。手工版本保留完整历史，不会被后续模型结果覆盖。

自动入队用原文+配置+模板唯一键。同一成功输入的显式“重新生成”是一次新的付费作业，持久化 manual nonce；同会议已排队或在途时重复点击复用当前作业。失败/不确定会拒绝强制新建，必须使用“重试”以复用有效分段结果。未知时间只显示文件名日期候选，不计入任何当天；用户补充开始时间后按所选时区分组。

确认项用规范化内容与可靠原文引用的 SHA256 作身份，模型序号变动不转移确认状态。手工保存同时比对基底版本 ID 和编辑修订号；旧编辑器不能覆盖已采用的另一版本。日摘要按每个作业保留结果缓存，采用历史版本可恢复对应旧缓存；晚到的旧输入响应只能进入历史缓存，不覆盖当前日期展示。手工版今日摘要只把当前正文作为事实来源，不再传旧机器辅助重点/问题。后台本地扫描与生成作业各用独立合并信号，在模型请求等待期间仍能更新原文状态；仅数据或设置实际变化时通知页面，空闲30秒恢复检查不反复重建页面。原文在途变更时仍显示实际旧请求的生成阶段，同时标记输入已变；不会排第二个活跃作业或自动付费生成新输入。

2026-11-17 验证：最新 Core 全套 `dotnet test tests/MeetingAudioAgent.Tests/MeetingAudioAgent.Tests.csproj -c MinutesStore`，146 项通过，其中纪要存储/协调层23项。涵盖独立数据库兼容、并发防重、在途恢复、局部缓存、手改/确认保留、多片单会与首中尾排序、历史导入、只读页面、自动范围、北京午夜、未知时间、部分转写、过期候选、日缓存与显式重生成；补充确认身份、编辑冲突、A→B→A摘要缓存复用、旧响应晚到、无变化不刷新和在途原文变更的回归。使用临时数据目录、假生成器和不可用凭据标记；未使用真实 API、key 或用户数据库。此结果是测试证据，仍需独立评审和整体验证。
