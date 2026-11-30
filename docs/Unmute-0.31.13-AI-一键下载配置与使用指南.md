# Unmute 0.31.13 下载、配置与使用全指南（AI 一步到位版）

> **适用对象**：Windows 10 / 11 x64 上的 **Unmute `0.31.13` 标准正式版**（支持安装版与便携版）。  
> **用法**：将本文件直接发给具备本机操作能力的 AI（如 Antigravity、Codex、Claude Code、Cursor 等），并附上【直接复制给 AI 的启动指令】；也可以由用户本人按步骤手动完成。

---

## 0. 直接复制给 AI 的启动指令

把下面这段话连同本指南一起发给 AI 即可开始：

> 请完整阅读本指南，在我当前的 Windows 用户下，一步到位完成 **Unmute `0.31.13`** 的下载、校验、安装（或升级）、配置与验收：
> 1. 先运行第 3.2 节只读脚本，核对本机是否已有旧版、运行状态、数据目录与待处理队列；确认安全后再按第 3.3 节下载、校验 SHA-256 并安装。
> 2. 所有非敏感默认项按第 2 节「推荐配置矩阵」直接落地，无需逐项追问；已有可用配置时优先沿用。
> 3. 涉及网页登录、扫码、短信验证码、实名认证、服务开通、计费确认，以及填写任何 **API Key / CalDAV 授权码** 时，必须暂停并交给我本人操作；只告诉我「在哪个页面 → 点哪个按钮 → 填到哪里 → 看到什么后回复什么」。期间不要截图、不要读取密码框或剪贴板、不要把任何密钥写入命令行/日志/聊天。
> 4. 发送任何会产生费用的云端连接测试或样例处理前，先说明目标地址、发送内容与范围，经我确认后再执行。
> 5. 全流程结束后，按第 11 节模板如实汇报各项状态。

---

## 1. AI 执行协议与安全红线

AI 在执行全流程时必须遵守以下 5 条规则：

1. **执行顺序固定**：`环境与版本核对 → 下载与校验 → 安装/升级 → 录音与目录配置 → 语音转写配置 → 会议纪要配置 →（可选）日历同步 → 样例验收 → 按需开启自动化`。遇到需要用户接手的步骤时，先把所有可独立完成的步骤做完，再集中交接。
2. **先查队列，再启旧实例**：正常启动 Unmute 可能会自动恢复上次未完成的转写/纪要队列。若本机已有旧数据目录且不能确认队列为空或都在本次授权范围内，先不要直接启动旧实例，改为告知用户或使用 `--data-dir <空目录>` 隔离试用。
3. **凭据零接触**：API Key 与 CalDAV 授权码均由 Windows 当前用户的 **DPAPI** 加密保存（跨用户/跨电脑不可直接复制）。AI 只能填好非敏感字段（地址、模型、目录、超时、并发等），定位到密码框后交由用户本人粘贴并回复「已填转写 Key / 已填纪要 Key / 已填日历授权码」。
4. **按能力自动降级**：
   - 具备**桌面/UI 操作能力**时：在 Unmute 界面内完成填写、保存（底部「保存」或 `Ctrl+S`）与测试。
   - 仅具备**终端与文件能力**时：由 AI 完成下载、SHA-256 校验、静默安装、目录准备与非敏感 `settings.json` 预配置（仅在 Unmute 未运行且用户无冲突草稿时写入），随后给出确切界面路径引导用户粘贴密钥并点击保存。
5. **费用与隐私透明**：模型列表、连接测试、样例转写、纪要生成均会访问云端服务，可能产生按量计费；执行前须简明告知服务地址与发送内容，获确认后触发。

---

## 2. 首次使用推荐配置矩阵（AI 默认决策表）

当用户没有指定特殊厂商、公司内网配置或定制参数时，AI 直接采用下表默认值：

| 配置项 | 首次使用推荐默认 | 说明 |
| --- | --- | --- |
| **安装方式** | 安装版 `Setup.exe`（默认路径） | 无需管理员权限，装在 `%LOCALAPPDATA%\Programs\MeetingAudioAgent`，自带 .NET 10、FFmpeg 与 CAM++ 声纹模型。明确要求便携或隔离试用时用 `portable.zip`。 |
| **系统要求** | Windows 11 x64 或受支持的 Windows 10 x64 | 界面依赖 Microsoft Edge WebView2 Runtime；安装版缺省会联网补装。 |
| **麦克风** | 跟随「系统默认」设备 | 仅在用户指定固定外接麦/耳麦时切换并开启「记住所选麦克风」。 |
| **录音归档目录** | `%USERPROFILE%\Documents\MeetingRecordings` | 应用自动维护 `原始录音` 与 `转写与纪要` 子目录。 |
| **外部录音文件夹** | 初始留空 | 验收时仅临时导入单条样例所在目录，测完可移除。 |
| **默认导出文件夹** | `%USERPROFILE%\Documents\录音助理导出` | 导入录音生成的已采用纪要归档到此处的 `会议纪要` 子目录。 |
| **录音过滤门槛** | 最短录音 `60` 秒 / 最短有效人声 `10` 秒 | 过滤误触短录音；填 `0` 可关闭。 |
| **语音转写（ASR）** | 阿里云百炼中国站 · 华北2（北京）· 默认业务空间 | 模型固定 `qwen-audio-3.1-asr-flash`；新配置优先用业务空间专属域名 `https://<API Host>/api/v1`，通用快速接入可用 `https://dashscope.aliyuncs.com/`，工作空间留空。 |
| **会议纪要（LLM）** | 获授权的 OpenAI 兼容 Chat Completions 服务 | 可使用火山方舟通用推理（`https://ark.cn-beijing.volces.com/api/v3` + 实际模型/接入点 ID），或其他兼容 `POST .../chat/completions` 的服务（如 DeepSeek、OpenAI、公司内网网关等）。 |
| **会议时区与高级参数** | `Asia/Shanghai`，其余沿用默认 | 默认转写并发 16、超时 180s；纪要初始并发 8、超时 600s、单次输入 36000 字符、输出 6000 Token。 |
| **自动化开关** | 首次配置均保持**关闭** | 「自动录制会议」「自动转写新录音」「自动整理和归档纪要」均先关闭，样例验收通过后再按用户意愿开启。 |

---

## 3. 下载、校验与安装（含 AI 一键脚本）

### 3.1 官方公开下载地址与校验值（`0.31.13`）

- **主发布页（推荐）**：https://github.com/JJ-YOYO730/MEGA-Unmute/releases/tag/v0.31.13
- **备用下载站（同一套包）**：https://github.com/JJ-YOYO730/unmute-downloads/releases/tag/v0.31.13

| 文件名 | 用途 | 字节数 | SHA-256 |
| --- | --- | ---: | --- |
| `Unmute-0.31.13-win-x64-Setup.exe` | Windows 安装版（推荐） | `118727307` | `e403e1c12e3a86934246838c04c3ba03af689225defcce89b99895ab13de9905` |
| `Unmute-0.31.13-win-x64-portable.zip` | 免安装便携版 | `151056723` | `c3ad12b17e20389ef3150043dda0f096d39e1e2fdab416b3b52517d47b0f8914` |
| `SHA256SUMS.txt` | 官方哈希清单 | `376` | `2d6a8a386d06a9d07866d99cbff027ae5d1ca62712b9d2154b6c37c7c87f74b7` |

直链地址：
- 安装版：`https://github.com/JJ-YOYO730/MEGA-Unmute/releases/download/v0.31.13/Unmute-0.31.13-win-x64-Setup.exe`
- 便携版：`https://github.com/JJ-YOYO730/MEGA-Unmute/releases/download/v0.31.13/Unmute-0.31.13-win-x64-portable.zip`

### 3.2 第一步：检查本机现有环境（只读）

AI 先运行下面这段只读 PowerShell，确认是否已安装旧版、进程是否在跑、数据目录是否存在：

```powershell
$regPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MeetingAudioAgent'
$install = Get-ItemProperty -LiteralPath $regPath -ErrorAction SilentlyContinue
$installDir = if ($install.InstallLocation) { $install.InstallLocation } else { Join-Path $env:LOCALAPPDATA 'Programs\MeetingAudioAgent' }
$exePath = Join-Path $installDir 'MeetingAudioAgent.App.exe'
$dataDir = Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent'

[pscustomobject]@{
    InstalledDisplayName = $install.DisplayName
    InstalledVersion     = $install.DisplayVersion
    InstallDir           = $installDir
    ExeExists            = (Test-Path -LiteralPath $exePath -PathType Leaf)
    ExeFileVersion       = if (Test-Path -LiteralPath $exePath) { (Get-Item -LiteralPath $exePath).VersionInfo.FileVersion } else { $null }
    RunningProcesses     = @(Get-Process -Name 'MeetingAudioAgent.App' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id) -join ','
    DataDirExists        = (Test-Path -LiteralPath $dataDir -PathType Container)
    SettingsExists       = (Test-Path -LiteralPath (Join-Path $dataDir 'settings.json') -PathType Leaf)
    DbExists             = (Test-Path -LiteralPath (Join-Path $dataDir 'meeting_audio.db') -PathType Leaf)
} | Format-List
```

- 若 `ExeFileVersion` 已是 `0.31.13.0`（或 `0.31.13`）：无需重复安装，直接跳到第 4 节。
- 若存在旧版本且正在运行：先请用户从系统托盘右键「退出」Unmute（或确认没有正在录音/转写后再安全退出），**切勿在录音进行中强杀进程**。升级前建议顺手备份 `%LOCALAPPDATA%\MeetingAudioAgent\meeting_audio.db` 与 `settings.json`。

### 3.3 第二步：下载、校验并安装

#### 方式 A：安装版（推荐，支持一键静默安装/覆盖升级）

```powershell
$ErrorActionPreference = 'Stop'
$downloadDir = Join-Path $env:TEMP 'unmute-0.31.13-setup'
New-Item -ItemType Directory -Path $downloadDir -Force | Out-Null

$url = 'https://github.com/JJ-YOYO730/MEGA-Unmute/releases/download/v0.31.13/Unmute-0.31.13-win-x64-Setup.exe'
$setupExe = Join-Path $downloadDir 'Unmute-0.31.13-win-x64-Setup.exe'
$expectedBytes = 118727307
$expectedSha256 = 'E403E1C12E3A86934246838C04C3BA03AF689225DEFCCE89B99895AB13DE9905'

curl.exe -fL --retry 3 --retry-delay 2 -o $setupExe $url
$file = Get-Item -LiteralPath $setupExe
$hash = (Get-FileHash -LiteralPath $setupExe -Algorithm SHA256).Hash.ToUpperInvariant()

if ($file.Length -ne $expectedBytes -or $hash -ne $expectedSha256) {
    throw "校验失败! Bytes=$($file.Length) (期望 $expectedBytes), SHA256=$hash"
}
Write-Host "下载与 SHA-256 校验通过: $setupExe"

# 确保旧实例已退出后再执行静默安装（NSIS /S 静默安装到默认目录 %LOCALAPPDATA%\Programs\MeetingAudioAgent）
# 如需自定义安装目录，追加 /D=D:\Apps\Unmute（/D= 必须是最后一个参数且不加引号）
$proc = Start-Process -FilePath $setupExe -ArgumentList '/S' -Wait -PassThru
if ($proc.ExitCode -ne 0) { throw "安装程序退出码异常: $($proc.ExitCode)" }

# 核验安装结果
$installedExe = Join-Path $env:LOCALAPPDATA 'Programs\MeetingAudioAgent\MeetingAudioAgent.App.exe'
(Get-Item -LiteralPath $installedExe).VersionInfo | Format-List FileName, FileVersion, ProductVersion
```

> **提示**：NSIS 覆盖升级只会替换程序文件与快捷方式，**自动保留** `%LOCALAPPDATA%\MeetingAudioAgent` 下的所有录音、转写、纪要、声纹、设置与密钥。

#### 方式 B：便携版（免安装，或需要隔离空数据目录试用）

```powershell
$ErrorActionPreference = 'Stop'
$downloadDir = Join-Path $env:TEMP 'unmute-0.31.13-portable'
$targetDir = Join-Path $env:LOCALAPPDATA 'Programs\Unmute-Portable-0.31.13'
New-Item -ItemType Directory -Path $downloadDir -Force | Out-Null

$url = 'https://github.com/JJ-YOYO730/MEGA-Unmute/releases/download/v0.31.13/Unmute-0.31.13-win-x64-portable.zip'
$zipPath = Join-Path $downloadDir 'Unmute-0.31.13-win-x64-portable.zip'
$expectedBytes = 151056723
$expectedSha256 = 'C3AD12B17E20389EF3150043DDA0F096D39E1E2FDAB416B3B52517D47B0F8914'

curl.exe -fL --retry 3 --retry-delay 2 -o $zipPath $url
$file = Get-Item -LiteralPath $zipPath
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToUpperInvariant()

if ($file.Length -ne $expectedBytes -or $hash -ne $expectedSha256) {
    throw "校验失败! Bytes=$($file.Length) (期望 $expectedBytes), SHA256=$hash"
}
Expand-Archive -LiteralPath $zipPath -DestinationPath $targetDir -Force
Write-Host "便携版已解压至: $targetDir"
```

- **正常启动便携版**（沿用默认用户数据目录）：运行 `$targetDir\MeetingAudioAgent.App.exe`。
- **隔离试用便携版**（不影响原数据与队列）：
  ```powershell
  $trialData = Join-Path $env:TEMP 'unmute-trial-data'
  New-Item -ItemType Directory -Path $trialData -Force | Out-Null
  Start-Process -FilePath (Join-Path $targetDir 'MeetingAudioAgent.App.exe') -ArgumentList '--data-dir', $trialData
  ```

> **关于从终端启动 GUI**：部分自动化终端子进程会隐藏窗口或随终端结束而关闭 GUI。安装完成后，建议由用户从 **开始菜单 → Unmute** 或桌面快捷方式打开主窗口，确认能正常进入「设置」（`Ctrl+,`）。

---

## 4. 配置录音、目录与基础参数

在 Unmute 中按 `Ctrl+,` 打开「设置」（或在左侧栏点击「设置」）。修改后底部会出现「保存」按钮（快捷键 `Ctrl+S`）；其中「录音设备」区块的开关为**即时生效**。

### 4.1 界面配置核对表（设置 → 录音）

| 设置路径 | 推荐值 / 操作方法 |
| --- | --- |
| **录音 → 录音与导出位置 → 录音文件夹** | 首次配置先留空；需要监控外部录音笔/第三方软件输出目录时，点「添加文件夹」选择对应目录。 |
| **录音 → 录音与导出位置 → 默认导出文件夹** | 默认 `%USERPROFILE%\Documents\录音助理导出`。需要更改时点「选择…」指定可写本地目录。 |
| **录音 → 录音设备 → 麦克风** | 默认选「系统默认」；使用固定 USB 麦/耳麦时选中并开启「记住所选麦克风」。 |
| **录音 → 录音设备 → 跟随会议客户端静音** | `0.31` 支持飞书等客户端静音跟随（采用录音优先策略），需要时开启。 |
| **录音 → 录音设备 → 归档文件夹** | 默认 `%USERPROFILE%\Documents\MeetingRecordings`；可点「打开归档」验证可写性。其下自动包含 `原始录音` 与 `转写与纪要`。 |
| **录音 → 录音过滤** | 保持默认：最短录音 `60` 秒、最短有效人声 `10` 秒（填 `0` 可关闭过滤）。 |
| **录音 → 高级** | 默认扫描子目录；默认后缀 `.mp3,.wav,.m4a,.flac,.aac,.ogg`；完成策略「文件稳定」等待 `120` 秒。 |
| **录音 → 录音设备 → 自动录制会议** | **首次配置先保持关闭**，样例验收后再按需开启。 |

> **Windows 麦克风权限检查**：若录音没有麦克风声音，在 Windows 设置中搜索「麦克风隐私设置」，确认「允许桌面应用访问你的麦克风」已开启，并确认麦克风未在系统或硬件上静音。

### 4.2 （可选）终端 AI 预写非敏感配置模板

若本机是**全新安装**（`%LOCALAPPDATA%\MeetingAudioAgent\settings.json` 尚不存在）且 Unmute **尚未运行**，只有终端权限的 AI 可提前写入如下非敏感基准 `settings.json`，减少用户手动输入（**绝对不要在 JSON 中放任何密钥**）：

```json
{
  "InputDirectories": [],
  "OutputDirectory": "C:\\Users\\<当前用户名>\\Documents\\录音助理导出",
  "Recursive": true,
  "AudioExtensions": [".mp3", ".wav", ".m4a", ".flac", ".aac", ".ogg"],
  "CompletionPolicy": 0,
  "StableSeconds": 120,
  "RecordingMinimumSeconds": 60,
  "RecordingSpeechMinimumSeconds": 10,
  "AutoProcessNewRecordings": false,
  "ApiBaseUrl": "https://dashscope.aliyuncs.com/",
  "Workspace": "",
  "Model": "qwen-audio-3.1-asr-flash",
  "AsrInFlightLimit": 16,
  "RequestTimeoutSeconds": 180,
  "MaxRateLimitRetries": 3,
  "TextApiBaseUrl": "",
  "TextApiModel": "",
  "TextReasoningEffort": "",
  "AutoGenerateMinutes": false,
  "MeetingsTimeZoneId": "Asia/Shanghai",
  "TextConcurrency": 8,
  "TextRequestTimeoutSeconds": 600,
  "TextMaxRateLimitRetries": 2,
  "TextInputCharacterLimit": 36000,
  "TextOutputTokenLimit": 6000,
  "TextUseMaxCompletionTokens": false
}
```

> 写入后启动 Unmute，用户只需在「设置 → 转写」与「设置 → 纪要」中分别粘贴 API Key 并点「保存」即可生效。

---

## 5. 配置语音转写（阿里云百炼 ASR）

> 若用户**仅需本机录音和回放**，可跳过第 5、6 节。

### 5.1 准备阿里云百炼账号与 API Key（用户本人操作）

AI 按以下 3 步引导用户（每次只交代当前一步；用户登录/实名/创建与粘贴 Key 期间暂停读屏与截图）：

1. **登录与实名认证**：
   - 登录 [阿里云中国站](https://www.aliyun.com/)（老用户用已有账号登录，不要重复注册）。
   - 确认已完成实名认证（个人认证可在「账号中心 → 实名认证」通过支付宝扫码完成；企业账号走组织流程）。
2. **进入百炼并确认北京地域与模型**：
   - 告知用户：首次进入百炼控制台可能自动开通服务，模型调用可能按量计费。
   - 打开 [阿里云百炼控制台](https://bailian.console.aliyun.com/)，顶部地域选 **「华北2（北京）」**，业务空间选 **「默认业务空间」**。
   - 确认模型 [qwen-audio-3.1-asr-flash](https://bailian.console.aliyun.com/cn-beijing/model/market/detail/qwen-audio-3.1-asr-flash) 可用（**不要选**带 `-streaming`、`-filetrans`、`-message` 后缀的模型）。
   - 可在 [北京免费额度页](https://bailian.console.aliyun.com/cn-beijing/costing-balance/free-quota) 核对余量与有效期。
3. **创建通用 API Key**：
   - 打开 [北京 API Key 页面](https://bailian.console.aliyun.com/cn-beijing/model/settings/api-key)，核对地域为 **华北2（北京）**，点「创建 API Key」（归属主账号、默认业务空间，备注可写 `Unmute 语音转写`）。
   - **不要**创建阿里云 AccessKey，也不要复制临时 Key；关闭弹窗后列表只显示掩码，请直接粘贴进 Unmute 密码框（需要跨机使用时存入密码管理器）。

### 5.2 在 Unmute 中填写并测试（设置 → 转写 → 语音转写服务）

| 字段 | 填写内容 |
| --- | --- |
| **服务地址（HTTPS）** | 公共域名填 `https://dashscope.aliyuncs.com/`；若使用业务空间专属域名（在[北京业务空间管理](https://bailian.console.aliyun.com/cn-beijing/settings/workspace)读取 `API Host`），填 `https://<实际API Host>/api/v1`。程序会自动补齐 `/api/v1/services/aigc/multimodal-generation/generation`。 |
| **转写模型** | 直接输入 `qwen-audio-3.1-asr-flash`（无需先点「获取模型列表」）。 |
| **高级 → 工作空间（可留空）** | 北京公共域名与同空间专属域名均**留空**（不要填「默认业务空间」四个字）。 |
| **API 密钥** | 由用户本人粘贴百炼通用 API Key。 |
| **自动转写新录音** | 首次配置先**关闭**。 |

**AI 交接话术模板**：
> 我已填好转写服务地址和模型 `qwen-audio-3.1-asr-flash`。请你在 Unmute「设置 → 转写 → 语音转写服务 → API 密钥」粘贴百炼 API Key，关闭显示完整 Key 的网页弹窗后，只回复我「已填转写 Key」（不要把 Key 发在聊天里）。

**保存与测试**：
1. 点击底部「保存」（`Ctrl+S`），请用户确认页面显示密钥状态为「已保存」。
2. 告知用户：点击「测试连接」会发送约 1 秒的合成测试音频至上述百炼地址，可能产生极少量费用。征得同意后点击「测试连接」。
3. （可选）行业术语、人名缩写可在「用量明细 → 热词管理…」中添加，能显著提升专有名词识别率。

---

## 6. 配置会议纪要（文字模型 LLM）

进入 **设置 → 纪要 → 文字服务**。Unmute 支持任意标准 **OpenAI 兼容 Chat Completions（`POST .../chat/completions`）** 文字服务，二选一即可：

### 方案 A：火山方舟通用推理 API

1. 登录 [火山引擎控制台](https://console.volcengine.com/home) 并完成实名认证。
2. 在 [方舟北京模型广场](https://ark.volcengine.com/region:cn-beijing/model) 与 [开通管理](https://ark.volcengine.com/region:cn-beijing/openManagement) 确认所选文字模型已开通并支持 Chat Completions，记下实际的模型 ID 或推理接入点 ID。
3. 在 [方舟北京 API Key 管理](https://ark.volcengine.com/region:cn-beijing/apikey) 创建通用推理 Key。
4. 填写到 Unmute：
   - **服务地址（HTTPS）**：`https://ark.cn-beijing.volces.com/api/v3`
   - **模型名称**：上面记下的实际模型 ID / 接入点 ID
   - **API 密钥**：用户本人粘贴方舟通用推理 Key

> **避坑提醒**：不要使用火山方舟个人 Agent Plan 地址（`/api/plan/v3`）或 Plan 专属 Key 直连 Unmute，除非服务商明确授权支持第三方 Chat Completions 直连。

### 方案 B：其他获授权的 OpenAI 兼容服务（DeepSeek / OpenAI / 公司内网网关等）

- **服务地址（HTTPS）**：填写 Base URL（如 `https://api.example.com/v1`）或完整 `.../chat/completions` 地址；不要填网页聊天地址，也不支持仅提供 Responses / Messages 协议的接口。
- **模型名称**：填写该接口实际可调用的模型 ID。
- **高级参数按需微调**：
  - 会议时区：中国大陆填 `Asia/Shanghai`。
  - 模型思考强度：留空则跟随服务端默认；支持推理强度的模型可填 `low` / `medium` / `high`。
  - 若服务端要求 `max_completion_tokens`（如部分新推理模型），勾选「兼容 `max_completion_tokens`」。
  - 更换服务地址后，出于安全绑定机制，**必须为新地址重新粘贴并保存一次密钥**。

**保存与测试**：
1. 交由用户粘贴纪要密钥并回复「已填纪要 Key」。
2. 点击「保存」（`Ctrl+S`），确认显示密钥「已保存」。
3. 告知用户：点击「测试连接」会发送固定短文本（不发送任何真实会议内容），可能产生少量费用；获同意后点击一次「测试连接」。
4. 看到 **「连接成功，模型已返回文字」** 即表示文字通道打通。

---

## 7. 配置日历同步（可选，0.31 新功能）

若希望在「今日概览」自动显示当日日程，或实现多平台日程互相占位，可进入 **设置 → 日历同步**：

1. 开启顶部 **「启用日历同步」**。
2. 在「日程来源」展开对应平台，填写 CalDAV 信息（授权码由用户本人粘贴，AI 不接触明文）：
   - **飞书**：服务器参考 `https://caldav.feishu.cn/...`
   - **钉钉**：服务器参考 `https://calendar.dingtalk.com/...`
   - **企业微信**：服务器参考 `https://caldav.wecom.work/...`
3. （可选）在「忙碌占位」中勾选「同步占位到钉钉 / 企业微信」，并选择占位标题显示方式（「仅显示忙碌与来源」或「使用原会议名称」）。
4. 点击「保存」后，点击右上角 **「立即同步」** 核验同步状态；开启后应用会每 **15 分钟**自动同步一次。

---

## 8. 端到端样例验收与自动化开启

连接测试通过仅代表接口可达，**完整验收需要跑通一条真实短样例**（约 90 秒、含至少 15 秒清晰人声，满足默认 60s/10s 过滤门槛）：

### 8.1 准备一条无敏感信息的测试音频

- **方法 1（推荐，用 Windows 自带录音机或 Unmute 本机录音）**：
  - 直接在 Unmute 顶部点「开始录音」，朗读约 70–90 秒虚构会议内容（例如包含明确结论、负责人和截止日期：“今天召开本地配置测试会议，决定本周三前由测试员完成演示文件检查并同步结果……”），点「停止」等待保存。
- **方法 2（导入外部音频）**：
  - 将准备好的 `.mp3` / `.wav` 单独放在一个新建空目录（如 `C:\Temp\unmute-sample`），文件名用 `unmute-config-test.mp3`。
  - 在 Unmute 按 `Ctrl+O`（或点顶部「导入录音」），选中该文件夹。

### 8.2 跑通「转写 → 纪要 → 归档」全链路

1. **转写**：在「全部录音」中勾选这条样例录音，点击底部「开始转写」（如提示文件未稳定，确认写完后点「确认录制结束」）。等待状态变为 **「已完成」**，点开「原始转写」核对文字、时间戳与音频试听。
2. **整理纪要**：打开该样例对应的会议页面，点击 **「整理会议」**（如使用已有数据目录且里面存有真实人物库，先提醒用户整理请求可能带上人物姓名与别名）。
3. **核对归档文件**：
   - 在界面中核对「结论与决定」「行动项」「讨论要点」是否与原话一致、原话证据能否定位试听。
   - 打开归档目录验证文件已生成，且文件名符合 `0.31.13` 规范：`YYYYMMDD-HHmm_<时长>_<标题>.html`（与同名 `.txt`），例如 `20261130-1500_2m_本地配置测试.html`。
     - 内置录音归档路径：`<归档文件夹>\转写与纪要\会议纪要\`
     - 外部导入录音归档路径：`<默认导出文件夹>\会议纪要\`
4. **清理测试目录 & 按需开启自动化**：
   - 若为验收临时添加了外部扫描目录，去「设置 → 录音 → 录音文件夹」将其移除并保存。
   - 询问用户是否开启以下三个自动化开关并按需保存：
     - `设置 → 录音 → 录音设备 → 自动录制会议`
     - `设置 → 转写 → 自动转写新录音`
     - `设置 → 纪要 → 自动为新录音整理和归档纪要`（也可在「全部录音」一键切换「自动转写并整理」）

---

## 9. 日常使用速查手册（Unmute 0.31.13）

### 9.1 常用快捷键
| 快捷键 | 功能 |
| --- | --- |
| `Ctrl+K` | 打开全局命令面板（搜索会议、跳转页面、导入/录音、切换「Pip 演示模式」） |
| `Ctrl+O` | 导入录音文件夹 |
| `Ctrl+F` | 搜索录音 |
| `Ctrl+,` | 打开设置 |
| `Ctrl+S` | 保存当前设置草稿 / 保存转写修订 |
| `Alt+←` | 返回上一页 |

### 9.2 核心高频功能用法
- **多段录音手动合并（0.31 新增）**：同一场会议中途断录或分了两段时，在「全部录音」勾选 2 条及以上录音，点击底部合并操作即可按时间排序合并为一场会议，并自动复用已有转写，无需重复花钱重转。
- **卡住/部分失败的补救（0.31.13 新增）**：
  - 静音/无词收尾分片（`ASR_RESPONSE_HAVE_NO_WORDS`）现已自动容错，不再卡死整场会议。
  - 若个别分片因网络波动失败，在「全部录音」多选栏、单行「⋯」菜单或「今日概览」异常条直接点 **「重试失败片段」**（只补跑失败分片，复用已成功部分）。
  - 若需整场推倒重来，可在「全部录音」单行菜单点 **「重新转写」**。
- **会后认人与声纹沉淀**：在纪要页或「原始转写」中确认发言人姓名后，Unmute 会在本机自动沉淀 CAM++ 声音样本，后续新会议自动匹配；可在「人物 → 我」管理本人别名、声纹与跟进习惯。
- **我的跟进与个人助理**：所有行动项汇总在「我的跟进」（支持完成、改期、查看原话并试听、撤销）；可在「设置 → 个人助理」配置会后小结、下班收尾、勿扰时段与桌面悬浮 Pip（共享屏幕演示时按 `Ctrl+K` 开启「Pip 演示模式」可一键隐藏）。
- **只读离线预览（安全查账/演示）**：退出托盘主程序后，可运行 `MeetingAudioAgent.App.exe --review-only --data-dir "%LOCALAPPDATA%\MeetingAudioAgent"`，在不携带密钥、不发任何网络请求的隔离临时副本中安全浏览历史会议。

---

## 10. 常见报错与排查速查表

| 现象 / 报错 | 原因与处理步骤 |
| --- | --- |
| **启动白屏 / 设置页打不开** | 系统缺少 WebView2 Runtime。下载安装微软 [WebView2 Evergreen x64 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section) 后重启 Unmute。 |
| **覆盖升级失败或提示文件被占用** | 旧版 Unmute 仍在系统托盘运行。右键托盘图标选「退出」，确认任务管理器无 `MeetingAudioAgent.App.exe` 后重新运行 `Setup.exe`。 |
| **录音列表不显示新音频，或进了「已过滤」** | 检查是否短于 `60` 秒或有效人声短于 `10` 秒；可在「全部录音 → 已过滤」中选中并点「恢复到录音库」，或到「设置 → 录音 → 录音过滤」调低阈值。 |
| **`401` / `InvalidApiKey` / 换电脑后报错** | 密钥错误、与地域/业务空间不匹配，或跨 Windows 用户导致 DPAPI 无法解密。在当前 Windows 用户下重新粘贴并保存对应 API Key。 |
| **更换纪要地址后提示重新填写密钥** | 正常安全机制（文字密钥与 `TextApiBaseUrl` 绑定，防止旧 Key 误发给新地址）。重新粘贴并保存即可。 |
| **`403` / 模型无权限** | 检查云端账号是否实名、服务是否开通、API Key 权限是否覆盖目标模型、以及是否触发「免费额度用完即停」。 |
| **`404` / 获取模型列表失败** | 部分网关不开放 `/models` 接口；无需依赖「获取模型列表」，直接手动填入控制台给出的准确模型 ID 并保存后测试连接。 |
| **`400` / 参数不支持** | 核对转写是否误填了 `/compatible-mode/v1`，或纪要是否误填了原生语音路径；部分模型不支持思考强度或需勾选「兼容 `max_completion_tokens`」。 |
| **`429` 限流或请求超时** | 在「设置 → 转写/纪要 → 高级」调低并发（如先降到 `2`–`4`），待额度恢复后用「重试失败片段」续跑。 |
| **需要导出诊断包排查** | 在「设置 → 关于 → 高级选项 → 导出问题日志…」，生成的诊断包仅含版本、状态与脱敏错误记录。 |

---

## 11. AI 完工验收回报模板

AI 完成全部可独立步骤（或完成验收）后，按如下结构如实回报；**严禁**将「已填地址」「已测试连接」虚报为「样例已跑通」，**严禁**在回报中出现任何完整或部分密钥：

```text
【Unmute 0.31.13 配置与验收回报】
1. 版本与安装：0.31.13 / 安装版（或便携版） / 实际 EXE 路径
2. 核心目录：
   - 本机数据目录：
   - 录音归档目录：
   - 外部扫描目录：
   - 默认导出目录：
3. 语音转写（ASR）：[待本人操作 / 已保存未测试 / 连接已测试、待跑样例 / 样例已完成]
   - 服务地址 / 地域与空间 / 模型 / 密钥已保存状态 / 连接测试回执
4. 会议纪要（LLM）：[待本人操作 / 已保存未测试 / 连接已测试、待跑样例 / 样例已完成]
   - 服务来源 / 服务地址 / 模型 / 密钥已保存状态 / 连接测试回执
5. 日历同步：[未启用 / 已配置并同步成功（平台列表）]
6. 自动化开关：自动录制=[开/关] | 自动转写=[开/关] | 自动纪要=[开/关]
7. 样例验收结果：[通过（含归档文件名核验） / 待跑样例]
8. 待您接手操作（如有）：明确页面、操作步骤与完成后需回复的口令
```
