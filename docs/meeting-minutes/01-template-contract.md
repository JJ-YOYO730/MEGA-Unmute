# 会议纪要固定母版与首页辅助数据契约

正文采用 `output/飞书妙记风格会议纪要生成提示词.txt` 的固定四栏母版。首页重点、证据和待确认事项采用 `docs/prompts` 的独立结构化结果，两套数据分别存储、分别生成。

已发现一个会直接破坏母版提取的边界：源 TXT 在说明文字中也出现了 `<!doctype html>` 和 `__MINUTES_DATA__`。在整份文件上取第一次 doctype 或全局替换占位符，会命中说明文字。先定位 `【固定 HTML 母版开始】`，再截取其后的完整 HTML；该片段内才只有一个数据占位符。

## 1. 来源与不可变范围

工作目录：`<项目目录>`。以下为实际文件完整读取后的 SHA-256，日期为 2026-11-17。路径相对工作目录，字节数包含源文件原有换行。

| 来源文件 | 字节数 | SHA-256 |
|---|---:|---|
| `output/飞书妙记风格会议纪要生成提示词.txt` | 26833 | `91633a467ee1236fe113af08bcf74c35e916d86266257f40bf6cd96e84c07878` |
| `docs/prompts/meeting.system.txt` | 5752 | `cf69aa17ce969dffcab5e98edfbe413fb2eded113f432e7f02a55d18926c712a` |
| `docs/prompts/README.md` | 8494 | `f9a1f092306fadb617e35ecf070c74ee5d89ba4f4bf359ef405fd06f19b840b1` |
| `docs/prompts/actions.json` | 6003 | `440f48ea13dafffdb14ce142cdb59d3b27588a386f816815f73d85c2e6328ca7` |
| `docs/prompts/extensions.md` | 9398 | `dcf95c36a463044117ee18bb3cc473b7b69ad3471dd607c608e80bb00c6defdc` |

正文 TXT 的 L49–284 为从 `<!doctype html>` 到 `</html>` 的母版，不含前后标记和末尾换行。保留源 CRLF 后，UTF-8 为 15312 字节，SHA-256 为 `e77a6ea889a30ea21a41ea22743d898752c19f922913d8ad901f2a9862b8db50`。整份 TXT 中 doctype 和占位符各出现两次，母版片段中各一次。

| 层次 | 来源边界 | 可适配部分 | 必须保留部分 |
|---|---|---|---|
| 正文规则 | 正文 TXT L1–47 | 调用供应商、输入封装、结构校验、重试与存储方式 | 取证规则、确定程度、四栏内容和顺序、数据字段语义、时间与引语规则 |
| 正文母版 | 正文 TXT L49–284 | 只将唯一 `__MINUTES_DATA__` 替换为完整 JSON | 其余 HTML、CSS、脚本、文字、字体层级、尺寸、颜色、图标、标签与边距逐字保留 |
| 辅助语义抽取 | `meeting.system.txt` 全文 | 映射已有转写导出字段；按上下文容量分块；应用另存证据 | 原句定位、身份确认程度、任务承接、条件、改口和覆盖范围 |
| 首页重点 | `extensions.md` L25–32 | 传入已收录范围、本地日期与证据；用 today 模式 | 最多五项、可为空、每条跨会引用带会议和原句 ID |
| 待确认 | `meeting.system.txt` 的 open、uncertainties 及 requested 任务 | 首页按现有字段展示和回听定位 | 保留“未定”“身份待确认”“未认领”等真实状态 |

源文件没有正式的机器可执行 JSON Schema；给出的是固定 JSON 形状、枚举与文字约束。应用可据此建立校验模型，不能把下文的实现建议称为原文件已有代码。

## 2. 正文数据结构与空值

依据：正文 TXT L25–40。

顶层键固定为 `title, date, meta, board, lead, topics, flow, chapters, decisions, actions, quotes`。正文全部为中文短句和句号，字段内容为纯文本。只有总览卡的简短要点可用 `**关键词**` 局部加粗。母版部分格子虽有富文本解析能力，调用方仍应遵循文字规则中的加粗范围。

| 字段 | 类型和嵌套结构 | 内容约束 |
|---|---|---|
| `title, date, meta, lead` | string | 未知为 `""`；title 只写会议名；lead 通常 1–2 句、约 45–90 字 |
| `board` | `{title,summary,cardsTitle,cards,tableTitle,columns,rows}` | title/cardsTitle/tableTitle 为 string；无内容的分组为空数组或空字符串 |
| `board.summary` | string[] | 有证据的核心结论 1–3 条；无证据时 `[]` |
| `board.cards` | `{title:string,items:string[]}[]` | 最多三卡，每卡最多四条；原料少时减少；小标题建议 4–16 字，短句尽量 8–22 字 |
| `board.columns` | string[] | 最多四列；有充分可比维度时用四列 |
| `board.rows` | string[][] | 最多三条数据行，表头另计；每行长度等于列数；每格尽量 16 字以内 |
| `topics` | `{title,groups:[{title,items:[{label,text}]}]}[]` | 全部文本为 string；三级结构为主题→子题→短标签＋具体事实；label 不带句末冒号 |
| `flow` | null 或 `{caption:string,steps:[{title:string,items:string[]}],note:string}` | 有真实先后/机制时为 2–4 阶段；只有并列观点时为 null；可选说明无内容用 `""` |
| `chapters` | `{at:string,title:string,text:string}[]` | 起始时间规则见第 4 节；按真实话题转折；每章通常 1–3 句、约 50–130 字 |
| `decisions` | `{outcome:string,problem:string,options:string[],basis:string}[]` | 结果→问题→讨论方案→决策依据；未选定的方案保留“待评估” |
| `actions` | `{task:string,owner:string,due:string}[]` | task 动词开头；owner、due 无证据用 `""`；task 不重复责任人和期限 |
| `quotes` | `{text:string,speaker:string,why:string}[]` | 有可定位引语时 1–3 条；text 不带外层引号，why 不带破折号或重复 speaker |

完整形状中的清单无内容用 `[]`，未知字符串用 `""`，没有流程用 `null`。禁止把空示例卡、空表格或示例文字送进页面。母版会裁切图卡和表格超出的条目，因此应用应在渲染前校验上限；超出总览容量的真实议题和已确认行动仍应保留在提纲、章节或行动清单。

辅助语义 JSON 的空值另有契约：所有键都返回，未知标量为 `null`，无条目为 `[]`。不能把辅助对象直接传入正文母版，也不能全局将两者的空值互换。

## 3. 固定标题、四栏与页面元素

依据：正文 TXT L16–23、L42–46，以及母版脚本。

- 主标题由母版组装：`智能纪要：` + `title` + 已知时的空格及 `date`。date 来自明确会议日期，格式 `YYYY年M月D日`。模型不得把“智能纪要：”重复写进 title。
- 栏目及顺序固定：`总结`、`智能章节`、`关键决策`、`金句时刻`，分别位于 summary、chapters、decisions、quotes section。
- 总结先总览卡，再总述、三级提纲；有真实阶段时才加浅绿流程图。表格用于有真实横向维度的方案、现状或下一步比较，无可比较行就省表。
- 章节先常规字重的录音内起点，再加粗章名和灰色摘要。一级二级三级列表符号依次为蓝色实心圆、空心圆、实心方块。
- “其他决策”下的 a. b. c. 是可执行行动清单；一级栏目中不另加“待办事项”。owner 与 due 缺失时页面不输出虚构占位名或日期。
- 引语用 `「」`；下一行 `——` + 可选 speaker + 释义。无可核对引语时保留金句栏目及母版的简短空态。
- `纪要 / 原始记录` 为固定静态页签。母版四个栏目各克隆一条固定反馈行：`智能纪要反馈收集 [该内容不支持导出查看]`。HTML 源中该短语只定义一次；渲染后应为四条。
- 文末 AI 提示固定一条：`（注：部分内容可能由 AI 生成）`。总览卡和流程图内原有 `AI 生成` 小印记也属于母版，原样保留。
- 空内容仍保留四栏；母版自动提供相应空态：未记录可归纳内容、未记录章节、未记录明确决策、未提取到可核对原话。

A4 纵向白底单栏。左右边距分别 29.25 pt / 31 pt，上下 27.75 pt。主标题 25.5 pt，栏标题 19.5 pt，正文 12 pt / 行高 19.5 pt。正文 #1F2329，活动页签与列表 #1456F0，摘要 #646A73，细线 #BBBFC4；总览三卡浅紫、浅青、浅黄绿，表头浅灰。布局自然分页，不指定五页。可打印时使用 100% 缩放、CSS 页边距、背景图形，关闭浏览器页眉页脚。

## 4. 事实、引用、说话人与时间

依据：正文 TXT L8–20；`meeting.system.txt` L3–14；`README.md` L58–62。

输入支持普通文本、说话人对话、SRT/VTT、ASR JSON。`subtitles` 中 start_time/end_time 按录音起点秒解析；其他来源按显式单位。有时间轴按起点排序，同起点保留原序；无时间轴保留输入序。顶层 duration 不能截断实际存在的字幕。

已有姓名/标签沿用。数字 N 在正文统一为 `说话人 N`（含半角空格）。只有用户对照或无歧义自我介绍可换成姓名；单纯被提及不产生说话人或负责人。可靠标签缺失时用中性动作表述，不凭语气或问答轮次编号。逐章核对问者、答者及动作方向。

每个方案、任务、数字、原话均核对发言位置及后续修订。明确同意、提议、待评估、个人判断、会上报告分别保留；“可以”“嗯”“先沟通”“如果可行”不能单独证明通过。后文否定、缩小范围或撤回时采用最后明确范围，并保留形成分歧的必要事实。责任要按具体动作核对，发送、补资料、实施等可分别归属不同人。

正文日期和 meta 只采用明确给出的会议日历信息；meta 可组合 `M月D日(周X) HH:mm (GMT+08)` 中真正已知的部分，缺日历时间则空，不默认 GMT+08。文件名数字、上传日期、处理时间、文件修改时间、字幕相对秒均不能代替会议日期。

章节 at 取该章第一条有实义字幕的 start_time，向下取整到秒：不足小时显示 mm:ss，达到小时显示 hh:mm:ss。节选沿用原录音位置，不归零。不知道时间则 `""`，保留章节。辅助 due.value 的当地日期换算必须另有真实会议时间/发言本地日期及时区，不能从章节位置直接获得日期。

金句每条为同一说话人的一段连续原话，只允许加标点、去首尾空白。不能改词、跨人拼接或拿摘要冒充。辅助 evidence 更严格：每段 quote 必须是对应 ref 原句中逐字连续片段，保留原语言；请求、应答、改口和期限需要多条 evidence 时分别引用。引文校验应回到原句而非模型摘要。

## 5. 模型数据与应用固定渲染

源 TXT 的原始输出协议是“完整 JSON 嵌入逐字 HTML”，并非 JSON-only。保持该提示词完全不改的可行接入为：

1. 读取并核对源文件；按母版标记边界截取模板，校验模板哈希及唯一占位符。
2. 将完整 canonical TXT 与真实转写交给模型，按原协议接收 HTML。
3. 只提取 `script#minutes-data[type="application/json"]` 的 JSON，校验形状、纯文本字段、容量、时间和引用；模型返回的其他 HTML 不作为应用母版。
4. 使用应用从 canonical TXT 截取的原始模板重新填入已校验 JSON。JSON 序列化后将每个 `<` 替换成字面 `\u003c`，防止输入结束 script 数据块。渲染脚本已通过 textContent 等方式填充文本，无需模型生成几何和样式。
5. 加载为自包含 UTF-8 HTML，等待脚本完成后展示/打印。界面可在文档外提供首页、回听和重生成等应用控件；导出正文保持原四栏。

若应用为成本/稳定性采用 JSON-only 请求，应将“仅返回 minutes-data，由宿主嵌入母版”写成独立的传输适配说明并单独版本化，明确这是应用适配层对输出包装的改变。canonical 源文件和母版继续原样保存，取证与正文语义保持来源约束；不要把这一适配伪装成源提示词本来要求的协议。

适宜的验证包括：源/母版哈希；占位符数为 1；输出还原数据占位后与原模板一致；四栏标题和顺序、四条渲染后反馈行、单一文末提示；空值、表格行宽、图卡上限；无时间素材和超过一小时素材；引文回查；打印无截断重叠。验证用虚构小样即可，无需打开真实会议或 PDF。

## 6. 首页辅助数据单独生成

依据：`meeting.system.txt` 全文；`extensions.md` L25–32；`actions.json` L91–101。

建议将一次会议的结果分成独立命名空间：正文 `minutes_data`，语义证据 `meeting_analysis`，首页聚合 `today_digest`。coverage、句 ID、证据、未决类型和辅助生成状态只存入辅助对象，不往正文 schema 追加新字段，也不往固定四栏插入新栏目。正文栏目可自然陈述原文未决事项，首页另提供待确认入口。

会议辅助对象由 `meeting.system.txt` 生成，保留 meeting_id、coverage、title、overview、topics、items、tasks、uncertainties。items.kind 区分 decision / proposal / report / risk / open；tasks 保留 assigned / requested、direction、owner、requested_from、recipient、condition、due 及 evidence。未确认 self 时不用 mine/waiting；未知或推测身份只保留原句锚点和待确认身份。

首页“待确认”可读取 items.kind=open、uncertainties，并按实际产品需求展示 assignment=requested 的尚未承接请求。只有原文明说的风险/阻塞才能产生 risk。不能为了填满首页制造未决项或把无人承接任务改为 assigned。`actions.json.render` 是另一种 Markdown 阅读包装；本轮固定正文由 canonical HTML 渲染，不用 render 替换正文。

“今天的重点”使用 `extensions.md` 的 today 模式另一次调用，输入 day、mode、coverage、meetings（含支持原句）。输出 overview 最多 30 字、items 最多五项；每条由短标题、细节与 sources 组成，每个 source 含 meeting_id 和 refs。摘要只作线索，每项回查原句；无材料时 overview=null、items=[]，不能由少量已收录会议声称覆盖全天。日期或会议归日不明时保留不确定性，不借文件修改时间归日。

本轮使用范围为会议整理、今日重点、待确认。remind、reconcile、tidy、替你做、关照、身份自动校正、公开查证、通知调度与消息外发不接入本轮流程。证据抽取可记录真实承诺和截止原话，承诺记录本身不会安排通知或发送消息。

## 7. 长文本的事实与证据保留

依据：`README.md` L58–62；`meeting.system.txt` L5–12；`extensions.md` L16–23。以下为应用实现建议。

1. **原句层。** 优先用导出 JSON Utterances；Id 保留为稳定句 ID，DisplayText 等价于 EditedText ?? OriginalText，StartMs 显式按毫秒，PersonId/PersonNames 保留对应关系，IdentitySource 的 Manual / Suggested / Unknown 分别为已确认 / 推测 / 未知。保留全部原句与时间映射；Markdown/TXT 预先给发言编号并保存映射。SRT 可能漏无有效时间范围的句子，宜保留 JSON/文本作为主输入。
2. **分块层。** 可容纳整场就不分块。按可用输入容量分块前先全场编号，保持顺序；块边界附少量前文尾句并标记仅供上下文，避免重计。每块 coverage=partial，保存局部 items/tasks、引用原句，以及后续改口、撤回、完成、改期、换负责人和条件变化的证据。保留每块索引、起止句、成功状态与覆盖范围。
3. **合并层。** 使用核心 system 的 mode=merge，输入按时序 batches 和带全局句 ID 的支持原话。局部结果只作索引；同事项按原话去重，旧决定与改口一起核对，明确撤回/当场完成任务离开开放 tasks。只有所有预期块齐备且调用方声明完整时为 full；丢块、失败或材料原为节选时保留 partial/unknown。
4. **正文层。** 最终 canonical 正文生成使用全场原句；超过单次上下文时可用已校验事实层及其原句上下文作为受控输入，显式保留全部议题、异议、条件、开放事项和最新修订，不只留下“结论的支持句”。压缩总览卡不会删除事实层证据。关键决策、责任人和金句均回查原句；摘要或分块标题不充当证据。
5. **首页层。** 使用已经合并并校验的辅助对象、支持原句和已知覆盖范围生成今日重点；保留 meeting_id/ref 以回听原句。“时段笔记”的最多六个议题/每题三点/最多二十章是其阅读目录限制，不能当作完整事实中间层的裁切上限。

需特别覆盖的失败样式是：前段承诺、后段撤回；前段两个动作、后段分别承接；同号说话人在不同块内并非同一人；“尽量”期限被写成硬期限；跨日会议缺日期归属；顶层 duration 小于实际字幕范围。原句、变更证据和覆盖状态应随生成结果保留，便于校验与后续重生成。
