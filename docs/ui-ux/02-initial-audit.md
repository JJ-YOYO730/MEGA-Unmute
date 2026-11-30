# 初始技术审计（改版前，Windows / WPF）

2026-11-17。依据 impeccable `audit.md` 与 `audit.native.md` 的技术检查维度，按 Windows WPF 调整适用项。源码位置指改版前版本。报告仅记录问题，不修改生产代码；未读取凭证、真实服务响应或录音正文。

## 平台一致性结论

**源码层面通过：这是原生 Windows 工具。** Window、TabControl、DataGrid、Button、ComboBox、PasswordBox、Expander、系统文件/目录对话框、托盘菜单和 MediaPlayer 构成一致的桌面交互。未发现 WebView、网页导航伪装或移动端导航套用。主要缺口在输入语义、系统主题适配和紧凑窗口下的布局。

范围：审查全部 App 源码、README、使用说明、既有测试入口；已核对本轮并行运行的 `artifacts/ui-ux/baseline/smoke-report.json`：发布版WPF原有11项冒烟成功，2次内存ASR请求、外网请求0。未做 Narrator/UI Automation 运行检查、实际显示缩放/高对比检查、GPU帧率/大数据性能测量。WPF 无 CDP，`impeccable detect` 不适用，未运行。未用 iOS 44pt、Android 48dp、刘海/返回手势/手机横屏/Dynamic Type 等规则扣分；桌面使用 DIP、系统高对比、可调整窗口和键盘语义。

## 技术健康评分

| # | 维度 | 分数 | 主要依据 |
| --- | --- | ---: | --- |
| 1 | 可访问性 | 2/4 | 原生控件保留默认语义与键盘基础；大量输入没有关联 Label/UIA名称，状态无主动播报，边缘对比度不足 |
| 2 | 性能 | 3/4 | 异步任务与刷新门存在；无昂贵动画；但每次状态刷新全量清空重建录音/人物/句子集合 |
| 3 | 外观与主题 | 1/4 | 有 Ink/Muted/Accent 等少量资源，仍大量固定浅色和 StaticResource，无系统高对比分支 |
| 4 | Windows 平台一致性 | 3/4 | 使用原生窗口/表格/对话框/托盘；错误集中在模态提示，缺少表单就地恢复与快捷访问键 |
| 5 | 窗口适应性 | 2/4 | 星号分栏、WrapPanel和部分ScrollViewer存在；1050×700最小窗及固定列宽限制高DPI、小屏和长内容 |
| **合计** | **源码静态暂评** | **11/20** | **可接受，但需显著改进；不是运行可访问性认证** |

P0：0；P1：3；P2：5；P3：0。三个优先项是可辨识输入、系统高对比适配、较小工作区可达性。P1-03为源码推导的明确尺寸约束风险，实际截断形态仍需窗口实测。

## 按优先级的问题

### [P1-01] 输入框与组合框缺少程序关联的名称

- 位置：SettingsView.xaml:4–16；RecordingDetailView.xaml:8–15；PersonsView.xaml:8；MainWindow.xaml:8。
- 分类：可访问性。
- 证据：输入前使用 TextBlock，而非 `Label Target`；全文未配置 `AutomationProperties.Name/LabeledBy`。例如 Workspace/ApiKey、RangeStart/RangeEnd、PersonName/MergeTarget、PersonChoice/ScopeChoice、RecordingSearch/RecordingFilter。若干 Tooltip 不构成统一、稳定的 UIA 名称契约。
- 影响：视觉标签能看到，但使用 Narrator 或语音操作时难以区分输入目的、起点/终点、人物/范围，尤其个人密钥及多个“导入/选择”按钮。原生控件本身存在，并不等于表单关联完整。
- 适用标准：Windows UI Automation 的可访问名称/标签关联原则；与 WCAG 1.3.1、3.3.2、4.1.2 目标一致，未声称已作完整合规测试。
- 建议：为每个输入添加 `Label.Target` 或明确 UIA Name/LabeledBy/HelpText；同名浏览按钮说明其对象；保留 native 控件角色和现有 x:Name。
- 建议命令：`$impeccable harden`。

### [P1-02] 固定浅色体系没有跟随系统高对比

- 位置：App.xaml:3–13；MainWindow.xaml:4–5；SettingsView.xaml:2。
- 分类：外观与主题 / 可访问性。
- 证据：Window背景、DataGrid行/交替行/网格线、按钮、提示框等多处直接指定HEX或White；少量颜色资源也为StaticResource；无 `SystemColors`、`SystemParameters.HighContrast` 或主题切换处理。
- 影响：Windows高对比用户无法依赖系统设定获得统一的前景/背景/选择区分；局部保留默认控件系统色、局部固定浅色，也可能混出难读状态。系统黑暗主题未自动跟随是产品能力缺口，高对比适配具有更直接的可访问性影响。
- 适用标准：Windows对比度主题与系统颜色可访问性原则。未以缺少Android Dynamic Color或iOS材质作为缺陷。
- 建议：集中语义资源；高对比时使用系统色/动态资源；核对选中、焦点、禁用、错误四种状态；普通浅色体系可继续保留。
- 建议命令：`$impeccable colorize`、`$impeccable harden`。

### [P1-03] 最小窗口超过部分常见缩放工作区，关键区域不能充分收缩

- 位置：MainWindow.xaml:1（1320×880，Min1050×700）；RecordingDetailView.xaml:5–6（编辑栏Min345及固定列）；PersonsView.xaml:5–11；SettingsView.xaml:3、11、16。
- 分类：窗口适应性。
- 证据：1366×768在150%显示缩放时逻辑工作区约911×512 DIP，低于最小1050×700；1920×1080在200%时约960×540 DIP，同样不足。人物页无整体滚动/分栏切换，表格固定列占据不少空间；详情有两栏与固定列/最小宽度叠加。
- 影响：小屏/较大缩放使用者可能无法把整个窗口和页尾关键操作置于工作区；人物页和设置双栏长文本增加拥挤。具体截断/水平滚动程度需实测，不把源码推导当截图证据。
- 适用标准：Windows可调整窗口、显示缩放与内容可达性原则；不要求此桌面工具适配手机。
- 建议：根据窗口可用宽度采用紧凑排列、明确最小内容宽度与必要滚动；确保保存/错误恢复按钮始终可达；实际验收1050×700、较小工作区和150%/200%缩放。
- 建议命令：`$impeccable adapt`、`$impeccable layout`。

### [P2-01] 静态辅助文本在主窗背景上的对比度只有约4.49:1

- 位置：App.xaml:3–4、13（Muted #617386；Window背景#F3F6F8）；MainWindow.xaml:3、16（ModelStatus/底部Status继承该组合）。
- 分类：可访问性。
- 证据：按sRGB相对亮度计算，#617386/#F3F6F8≈4.49:1，略低于普通小字4.5:1目标。Muted/白色≈4.88:1，白色/Accent #147D8A≈4.85:1，Ink/按钮背景≈12.63:1，信息条#245D65/#E1F0F0≈6.34:1；不能把全部配色报为失败。
- 影响：模型/队列操作说明在较差屏幕或低视力场景下有窄幅可读性缺口；该项计算基于声明色，未做实际像素/抗锯齿读取。
- 适用标准：WCAG 1.4.3的4.5:1作为可测量设计目标。
- 建议：略加深Muted并保留足够余量；在实际承载背景上分别核对。
- 建议命令：`$impeccable colorize`。

### [P2-02] 后台状态变更没有明确的辅助技术通知

- 位置：MainWindow.xaml:3、16；MainWindow.xaml.cs:44–55；RecordingDetailView.xaml:20；PersonsView.xaml:14；SettingsView.xaml:2。
- 分类：可访问性。
- 证据：QueueStatus、ModelStatus、Status、Notice仅赋值Text，没有 `AutomationProperties.LiveSetting` 或对应AutomationPeer播报逻辑。
- 影响：焦点仍在编辑器时，使用辅助技术的用户可能不知道操作完成、失败、队列暂停或模型不可用。不能把整个高频状态流都设置为强制播报。
- 适用标准：Windows UIA通知/LiveRegion原则；与WCAG 4.1.3目标一致。
- 建议：给明确完成/错误区域设置适度的通知机制；高频进度保持安静；保留可回读的状态文本。
- 建议命令：`$impeccable harden`。

### [P2-03] 表单错误只弹窗，没有定位到具体字段

- 位置：SettingsView.xaml.cs:34–63；MainWindow.xaml.cs:37–42。
- 分类：Windows一致性 / 可访问性。
- 证据：SaveValues逐项抛InvalidOperationException；RunAsync捕获后MessageBox显示；没有Validation.ErrorTemplate、字段错误说明或Focus跳转。
- 影响：设置页较长且滚动，关闭错误弹窗后用户需自行找到错误字段；数值输入重复试错成本较高。业务校验已存在，问题是定位和恢复反馈。
- 适用标准：Windows表单错误恢复原则；与WCAG3.3.1/3.3.3目标一致。
- 建议：保留现有校验规则；错误摘要与字段就地错误关联，必要时滚入视图并聚焦首个无效字段；不在视觉改版中修改取值范围。
- 建议命令：`$impeccable clarify`、`$impeccable harden`。

### [P2-04] 状态刷新全量重建集合，焦点/滚动与大库性能仍有风险

- 位置：MainViewModel.cs:40–55；RecordingDetailView.xaml.cs:44–56、72–87；PersonsView.xaml.cs:22–40。
- 分类：性能 / 可访问性。
- 证据：每次引擎事件GetRecordings/GetPersons后Clear/Add整个集合；详情至少重建句子行对象，后台快照可能再次重建。已有按ID恢复选择/草稿机制，但未保存DataGrid键盘焦点、当前单元格、滚动锚点或SampleList选择。
- 影响：长录音/大量录音及频繁状态更新时会增加分配和UI刷新工作；键盘/读屏上下文及样本选中项可能随替换失去。此为代码路径风险，未测得实际掉帧或声称默认DataGrid虚拟化失效。
- 适用标准：Windows键盘连续性/列表性能原则。
- 建议：本次保持已有ID/版本保护；后续按稳定ID增量更新并测量真实规模，单独覆盖焦点/滚动/样本选择；不要为性能重构删除草稿保护。
- 建议命令：`$impeccable optimize`、`$impeccable harden`。

### [P2-05] 显式刷新详情会清空未保存正文，区别于已保护的后台刷新

- 位置：RecordingDetailView.xaml.cs:60–70、100。
- 分类：实现完整性 / 错误恢复。
- 证据：Refresh_Click直接LoadAsync；LoadAsync先Sentences.SelectedItem=null、Editor.Clear、RangeStart/End.Clear，没有草稿变更提示或保留策略。后台Refreshed和保存/重新匹配路径有保护，不能推论此显式入口同样保留草稿。
- 影响：编辑时点击看似普通的“刷新详情”会失去未保存输入，需要重新输入。源码能够确定清空行为；本次未交互复现。
- 适用标准：Windows数据输入恢复/防止意外丢失原则；不判定为严重不可逆数据库损坏。
- 建议：后续明确保留当前编辑会话，或在确实有脏草稿时提示；重构前用延迟保存和后台刷新回归守住现有边界。
- 建议命令：`$impeccable harden`、`$impeccable clarify`。

## 系统性模式

- 输入视觉标签与程序关联分离，多个页有相同缺口；应统一处理，不只修一个输入。
- 少量资源与大量固定色混用，没有主题/高对比策略。
- 以固定宽度与两列布局解决默认窗口，缺少紧凑工作区的明确规则。
- 已正确识别异步操作和用户草稿竞争；任何UI整理必须把这些保护当作既有功能，不能通过全页重新加载简化事件处理。

## 正向证据与需要保持的做法

- 原生控件/系统对话框提供角色、焦点和Windows交互基础；未替换成纯绘制控件或只有鼠标可用的表面。
- 双击均有按钮替代入口；Ctrl/Shift多选、只读DataGrid及清楚的中文状态文字存在。
- 文本、推测、确认和锁定都有文字标签，没有仅靠颜色传递关键状态。
- 业务操作主要异步执行；刷新门与Dispatcher保护存在；下载可取消并在finally恢复按钮状态，未见大幅动画或重复阴影等渲染负担。
- 已有11项隔离WPF冒烟，特别覆盖旧保存/重新匹配完成覆盖新草稿的竞态；使用合成音频和假ASR，不接触真实录音。
- 不确定请求、人物合并/删除、清除密钥、声音注册均有具体后果/范围确认；源文件只读与本地/云端边界清晰。
- 大部分被核对的正文/按钮组合达到4.5:1；问题集中在主窗背景上的辅助色组合。

## 建议行动顺序

1. **[P1] `$impeccable harden`**：补齐输入UIA名称、原生焦点状态和状态播报；保持全部命名与事件入口。
2. **[P1] `$impeccable adapt` / `$impeccable layout`**：让较小窗口及较大显示缩放下的保存/错误处理可达，验收实际Windows布局。
3. **[P1/P2] `$impeccable colorize`**：语义资源与系统高对比策略，修复Muted边缘对比度。
4. **[P2] `$impeccable clarify` / `$impeccable harden`**：表单错误定位及显式刷新详情的草稿保护；保持原有业务校验与异步边界。
5. **[P2] `$impeccable optimize`**：若实际大数据测量证实刷新成本，再做稳定ID增量更新与焦点/滚动回归。
6. **`$impeccable polish`**：统一间距、字号、按钮层级并复核四页状态。

修复后重跑 `$impeccable audit`，评分应以新的源码及实际Windows运行证据更新。当前报告不把未运行的Narrator、高对比、显示缩放或大数据性能检查标为通过。
