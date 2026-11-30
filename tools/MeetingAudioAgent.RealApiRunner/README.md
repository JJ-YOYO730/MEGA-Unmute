# 双会议真实 API 验收入口

该控制台直接引用生产 Core、Voice，不增加依赖，不修改产品代码。录音仍由 `AgentEngine` → `AudioService` → `DashScopeClient` 处理，纪要由先于 Engine 初始化的 `MeetingMinutesCoordinator` → `MinutesGenerator` → `TextCompletionClient` 自动处理。HTTP 包装仅记录白名单元数据。实际上传只由操作者明确执行相应模式触发。

## 构建与入口

`dotnet build tools/MeetingAudioAgent.RealApiRunner/MeetingAudioAgent.RealApiRunner.csproj -c Release`

入口为 `tools/MeetingAudioAgent.RealApiRunner/bin/Release/net10.0-windows/MeetingAudioAgent.RealApiRunner.dll`。以下命令均在 `dotnet DLL` 后追加参数，路径需为绝对路径。

- `--bootstrap --profile-root PROFILE --config CONFIG`：标准输入仅接收一行 JSON `{ "asrKey": "...", "textKey": "..." }`，直接调用产品 `SettingsService` 保护到 Windows 当前用户 DPAPI。请使用父进程 stdin 管道传入。参数与配置中不能放密钥；该模式不联网。
- `--probe-text --profile-root PROFILE`：从 DPAPI 读取密钥，只调用一次产品文字连接测试。记录安全结果与真实 HTTP 元数据。
- `--run --profile-root PROFILE --input-dir INPUT --output-dir OUTPUT`：输入目录仅含两份已选择录音副本；扫描、严格完成确认后重新读取最新状态，再入队。未完成的新任务自动触发整场纪要。每两秒检查，只有状态变化才输出；`--timeout-minutes` 支持 1..120，默认 30 分钟。
- `--resolve-asr CHUNK_ID --resend --profile-root PROFILE --input-dir INPUT --output-dir OUTPUT`：操作者明确决定重新发送指定的不确定 ASR 分片。保留既往 Attempt，写入 `manual-asr-resend` 审计后恢复剩余 Pending 工作及自动纪要。该模式可能增加一次真实请求，必须同时提供两个显式开关；普通 `--run` 不会自动重发 Uncertain。
- `--retry-minutes MEETING_ID --profile-root PROFILE --output-dir OUTPUT`：明确重试文字整理；复用已持久化成功步骤，不启动 ASR Engine。
- `--queue-minutes MEETING_ID --profile-root PROFILE --output-dir OUTPUT`：为已有完整转写显式入队整理，不启动 ASR Engine。
- `--queue-all-minutes --reasoning-effort high --profile-root PROFILE --output-dir OUTPUT`：文字专用恢复，要求已有两场完整且非空转写。只初始化 Coordinator，Engine 不 Initialize/Resume；按当前配置分别 Queue 两场，在两条新配置任务都持久化后才允许网络。旧配置 Failed/Uncertain 任务保留原状，已完成的 ASR 不恢复、不重发。可沿用 profile 已保存设置，或显式提供本次使用的完整 `--config` 配置。
- `--confirm-meeting-times --profile-root PROFILE --output-dir 独立补充目录 --meeting-start "20261117_135957_Meeting_钉钉会议.mp3=2026-11-17T13:59:57+08:00" --meeting-start "20261117_141426_Meeting_飞书会议.mp3=2026-11-17T14:14:26+08:00"`：仅补录用户已确认的两场开始时间，再生成或复用 2026-11-17 日汇总。要求没有活动任务，并持有与 App 相同的 profile mutex。先以未创建的空凭据存在性视图完成两场元数据，确认没有临时单会议日任务，再用真实服务排最终双会议日任务；最多允许一次目标日文字 HTTP。没有 ASR 初始化、扫描、恢复或会议重生成。相同时间与已完成日摘要会复用；目标日 Failed/Uncertain 会拒绝自动重试。仅使用已保存的 high/65536/1200 配置，不接受配置覆盖，也不写设置文件。原会议纪要生成时日期为空；时间改变源指纹后原纪要显示待更新，保留原采用/人工版本、问题确认及正文，不将其重标为已更新。导出实际 DayDashboard 与补录说明到独立目录，保留父目录验收报告。
- `--status --profile-root PROFILE`：默认模式，严格只读现有 SQLite，不初始化 Engine/Coordinator、不联网、不自动重试。
- `--export --profile-root PROFILE --output-dir OUTPUT`：严格只读导出当前结果；可在失败后导出已保存证据。

状态与导出先把固定数据库及其已有 WAL 的一致字节快照复制到临时目录，再让 SQLite 打开副本；复制前后及副本 SHA256 必须一致。这样既保留未 checkpoint 的已提交内容，也避免 SQLite 在源 profile 创建 WAL/shm 侧文件。临时副本完成读取后清理；不会复制凭据、设置或 shm。

`--config` 使用没有密钥的 `AppSettings` JSON。示例见 `example.config.json`；实际 FFmpeg 与声纹模型需配置为本机绝对路径。可通过 `--ffmpeg`、`--voice-model`、`--text-output-limit` 等覆盖。输入目录必须与 profile 并列或在其外部：产品扫描会排除整个 profile 目录。

`--reasoning-effort high` 显式启用本次模型的高思考档位；该选项也保留 `none` 兼容值，没有参数时保留已保存值。配置变更成为独立的文字任务指纹，不修改先前失败任务的输入、配置或已完成 ASR。

当前 `example.config.json` 采用本轮验收配置：`TextReasoningEffort=high`、`TextOutputTokenLimit=65536`、`TextRequestTimeoutSeconds=1200`，保持思考开启。它是验收入口示例，不改变产品默认设置。

本次验收只接受显式授权的两条入口字符串 `https://dashscope.aliyuncs.com` 和 `https://ark.cn-beijing.volces.com/api/plan/v3`；HTTP 实际请求地址由原生产客户端解析，关闭重定向，不切换服务商或标准计费路径。两侧 HTTP 429 重试数均强制为零。

如用户明确确认真实会议时间，可在 run 时重复追加 `--meeting-start "原录音文件名.mp3=2026-11-17T14:00:00+08:00"`。没有这一参数时保持时间未知，文件名中的时间只作为候选。

## 结果与恢复

任何 HTTP、ASR、解析或生成失败会暂停 ASR，并阻断后续网络请求；失败或结果不确定不会自动重试。文字失败保存于产品会议任务库，修正后由操作者明确执行 `--retry-minutes`。`--run` 可继续已有 Pending/Queued 工作，遇到已有 Failed/Uncertain 会停止，不会把它们重发。

输出以原录音名加 ID 建立子目录，含 ASR TXT/JSON/Markdown/SRT、当前纪要 HTML/TXT/JSON、原句及引用辅助 JSON；另含日摘要、状态与验收报告、请求元数据。未知时间的会议不会伪造日摘要。请求日志含固定配置模型、阶段、request ID、状态、用量数值、输入/输出字节和耗时，不含 Authorization、原始请求体或响应全文。不会复制凭据、设置、数据库或原始音频。

ASR 与文字 HTTP 包装在完整收到响应后、交还生产客户端前，将响应及定位元数据用当前 Windows 用户 DPAPI 保护到 profile 的 `private-response-checkpoints`。密文内记录 transport、精确 endpoint、请求 model/reasoning、stage、call、状态与 request ID；ASR 另绑定分片指纹，文字的 chunk 为空。磁盘仅写随机文件名 `.dpapi` 密文；日志只记不含正文的定位字段和字节数。该私有防丢检查点不进入交付，没有自动重放或重试入口，捕获不会改变生产解析。

交付中 `状态与验收报告.json` 记录转写/字幕覆盖、纪要版本与输入一致性、辅助证据引用检查；`real-api-audit.jsonl` 记录每次真实请求。失败信息和部分结果将按实际状态保留，不能据文件存在推断验收通过。
