# 录音助理：WPF 界面统一规范

日期：2026-11-17。用途：界面设计与实现交接。本规范已由 WPF 资源字典实施；运行证据及适用边界以同目录最终复核和交付记录为准。

## 1. 方向与边界

采用克制、清晰的 Windows 桌面工具风格：保留青绿身份，强化录音列表、转写阅读、人物修订、设置表单的层次。保留原生窗口、四个选项卡、DataGrid、TextBox、PasswordBox、ComboBox、CheckBox、Expander 的操作习惯。视觉设计服务于连续处理与校对，不采用网站落地页的大标题、营销卡片、渐变背景、悬浮侧栏或装饰动效。

本次研究读取了 `README.md`、`src/MeetingAudioAgent.App/App.xaml`、`MainWindow.xaml`、三个 `Views/*.xaml`，以及 `artifacts/validation/final-published-page0.png`。工程为 `.NET 10 / WPF`，使用现有系统字体，无须引入字体、图标包、控件库或新依赖。

约束：仅规范表现层。原有算法、音频分片、网络协议、导出格式、数据结构、业务状态与功能保持原义；不新增状态判断、业务校验、异步流程或数据绑定。使用现有控件与事件名称。统一设计不能通过隐藏难处理的控件、删减说明或改变可用条件来实现。

## 2. 本地研究记录与取舍

已读取技能：`%USERPROFILE%/.agents/skills/ui-ux-pro-max/SKILL.md`、`%USERPROFILE%/.agents/skills/design-system/SKILL.md`，以及后者的 `references/token-architecture.md`、`references/states-and-variants.md`。

以下命令已执行成功，均为本地搜索；未联网、未安装包，未使用 `--persist`，没有生成第二套设计文档。

```powershell
python '%USERPROFILE%\.agents\skills\ui-ux-pro-max\scripts\search.py' 'desktop audio transcription productivity teal' --design-system -p '语音纪要助理' -f markdown
python '%USERPROFILE%\.agents\skills\ui-ux-pro-max\scripts\search.py' 'native controls keyboard focus resources density' --stack wpf
python '%USERPROFILE%\.agents\skills\ui-ux-pro-max\scripts\search.py' 'resources controltemplate focus validation' --stack wpf -n 8
```

| 搜索/参考建议 | 决定 | 本项目依据 |
|---|---|---|
| Minimalism & Swiss Style，网格、清晰层次、低装饰 | 采纳其原则 | 列表、编辑器和设置是主要内容；不做完整瑞士风格包装 |
| 文本对比、键盘导航、可见焦点、语义 token | 采纳 | 直接改善长时间校对和跨页面一致性 |
| Product Demo + Features、Hero、视频与 CTA | 舍弃 | 搜索给出营销页模式，与原生桌面工作流不符 |
| 录音红 + 波形蓝配色 | 舍弃 | 原应用已有青绿身份；本任务没有录音采集界面 |
| Plus Jakarta Sans / Google Fonts | 舍弃 | 中文 Windows 工具沿用 Microsoft YaHei UI；不下载字体 |
| 移动端 375px 断点、44pt/48dp 触控尺寸 | 舍弃直接照搬 | WPF 按 DIP、鼠标与键盘设计，以实际窗口约束检验 |
| 完全自绘 ControlTemplate | 有限采用 | 只在原生样式无法表达按钮/选项卡状态时使用；保留必要模板部件、焦点及可访问性 |
| ObservableValidator / MVVM 重构 | 本轮不采用 | 会扩大到依赖、校验与架构；现有校验行为不得变更 |
| pack URI、Freeze 资源 | 按需采用 | 不引入新素材；稳定画刷可在支持时冻结，不为此增添代码流程 |
| Windows 高对比系统资源 | 作为原生兼容要求 | 高对比时优先系统色；没有实测前不声称已支持 |
| 150–300ms 过渡、阴影、缩放反馈 | 简化 | 默认即时原生反馈；无需装饰动画或阴影。任何短过渡不能改变尺寸和位置 |

## 3. Token 结构与命名

采用「原始值 → 语义资源 → 组件样式」三层。`App.xaml` 或其合并 ResourceDictionary 是唯一颜色与尺寸来源；视图只引用语义资源或共享样式，不新增零散十六进制值。

- 原始颜色：`Color.Teal.600`、`Color.Ink.900`，类型 `Color`。
- 语义颜色：`Brush.Accent`、`Brush.Text.Primary`，类型 `SolidColorBrush`。
- 组件资源：`Button.Primary`、`Button.Secondary`、`Text.Heading.Page`，类型 `Style`。组件通过语义画刷取值。
- 尺寸：`FontSize.Body`（Double）、`Spacing.Section`（Double）、`Padding.Page`（Thickness）、`Radius.Panel`（CornerRadius）。不把 Thickness 与 Double 混用。
- 兼容现有 `Ink`、`Muted`、`Accent`、`Primary`、`Hint` 键，迁移时保留等价资源或统一替换全部引用，避免缺失资源。

当前仅规范浅色默认外观，不新增主题切换功能。是否拆分资源文件取决于实现规模；不必为了层次增加文件数量。

## 4. 语义配色

除标注外，以下均为不透明颜色。正文与背景应成对使用；浅色分隔线只用于分组，不单独承担控件边界或选中提示。

| ResourceDictionary 键 | 值 | 用途 |
|---|---|---|
| `Brush.Background.Window` | `#F3F6F8` | 窗口背景，沿用原身份 |
| `Brush.Surface` | `#FFFFFF` | 内容、表单、表格正文 |
| `Brush.Surface.Subtle` | `#F6F9FB` | 表头、次级分组、交替行 |
| `Brush.Surface.Hover` | `#EDF4F5` | 次级按钮、列表鼠标悬停 |
| `Brush.Surface.Pressed` | `#DEE9EC` | 次级按钮按下 |
| `Brush.Border.Subtle` | `#D7E1E7` | 面板与表格轻分隔 |
| `Brush.Border.Control` | `#7D929C` | 输入框、次级按钮的可辨边界 |
| `Brush.Text.Primary` | `#172A3A` | 标题、正文、输入值，沿用原墨色 |
| `Brush.Text.Secondary` | `#516777` | 说明、标签补充、状态栏 |
| `Brush.Text.OnAccent` | `#FFFFFF` | 青绿实底按钮文字 |
| `Brush.Accent` | `#147D8A` | 主要操作、选中标记，沿用原青绿 |
| `Brush.Accent.Hover` | `#106873` | 主要按钮悬停 |
| `Brush.Accent.Pressed` | `#0D555F` | 主要按钮按下 |
| `Brush.Focus` | `#006C78` | 键盘焦点，2 DIP 可见边框 |
| `Brush.Selection.Background` | `#DDF0F1` | 表格/选项卡选中背景 |
| `Brush.Selection.Foreground` | `#172A3A` | 浅青绿选中面上的文字 |
| `Brush.Selection.Border` | `#147D8A` | 选中边缘或标记 |
| `Brush.Disabled.Background` | `#E8EEF1` | 禁用面 |
| `Brush.Disabled.Foreground` | `#617386` | 禁用文字；仍维持清晰字形 |
| `Brush.Disabled.Border` | `#BBC8CF` | 禁用轮廓 |
| `Brush.Info.Background` | `#E1F0F0` | 全局发送说明、信息提示 |
| `Brush.Info.Foreground` | `#245D65` | 信息提示文字，沿用原提示配色 |
| `Brush.Success.Background` | `#EAF6EF` | 现有成功提示的可选底色 |
| `Brush.Success.Foreground` | `#216B45` | 成功文字 |
| `Brush.Warning.Background` | `#FFF7E5` | 现有需处理/不确定提示的可选底色 |
| `Brush.Warning.Foreground` | `#8A5300` | 警告文字 |
| `Brush.Danger.Background` | `#FFF1F2` | 删除/移除等破坏性操作的浅底 |
| `Brush.Danger.Foreground` | `#B3262E` | 错误文字、破坏性操作文字与边界 |

使用 WCAG 相对亮度公式对这些静态色对做了本地计算：白字/主青绿 **4.85:1**，墨色/窗口底 **13.54:1**，辅助字/白底 **5.90:1**，控件边界/白底 **3.25:1**，焦点/白底 **6.15:1**，信息文字/信息底 **6.34:1**，成功/警告/危险文字对各自浅底分别 **5.82 / 5.93 / 5.91:1**。这是 token 色值验证，不能替代实际控件、抗锯齿、系统主题和叠加状态的检查。

原辅助字 `#617386` 放在原窗口底 `#F3F6F8` 上为 **4.49:1**，因此正常说明文字统一加深到 `#516777`。原值仅可作为非关键禁用状态资源。

不以颜色推导业务状态。只有现有逻辑已经提供成功/警告/错误结果时才使用相应样式，同时保留完整文字；不因本规范新增“成功”“高置信”等判断。

可以直接写入资源字典的示例（值与上表一致）：

```xml
<Color x:Key="Color.Teal.600">#147D8A</Color>
<Color x:Key="Color.Ink.900">#172A3A</Color>
<SolidColorBrush x:Key="Brush.Accent" Color="{StaticResource Color.Teal.600}"/>
<SolidColorBrush x:Key="Brush.Text.Primary" Color="{StaticResource Color.Ink.900}"/>
<SolidColorBrush x:Key="Brush.Text.Secondary" Color="#516777"/>
<SolidColorBrush x:Key="Brush.Background.Window" Color="#F3F6F8"/>
<SolidColorBrush x:Key="Brush.Surface" Color="#FFFFFF"/>
<FontFamily x:Key="FontFamily.Ui">Microsoft YaHei UI</FontFamily>
<Thickness x:Key="Padding.Page">20</Thickness>
<Thickness x:Key="Padding.Control">12,7</Thickness>
<CornerRadius x:Key="Radius.Control">4</CornerRadius>
<CornerRadius x:Key="Radius.Panel">6</CornerRadius>
```

## 5. 字体、字号与排版

WPF 数值单位统一为 DIP（96 DPI 的逻辑像素），不写 pt/rem/CSS px。字体沿用 `Microsoft YaHei UI`，不下载或嵌入外部字体。窗口与 UserControl 均继承同一字体、字号与前景资源，避免只有 Window 受默认样式影响。

| 键 / 样式 | 值 | 用途 |
|---|---|---|
| `FontFamily.Ui` | `Microsoft YaHei UI` | 全部中文界面 |
| `FontSize.Caption` / `Text.Caption` | 13，Regular | 次级说明、表格补充、状态栏 |
| `FontSize.Body` / `Text.Body` | 14，Regular | 正文、按钮、标签、输入、表格 |
| `FontSize.Section` / `Text.Heading.Section` | 16，SemiBold | 文字修订、人物归属等组标题 |
| `FontSize.View` / `Text.Heading.View` | 20，SemiBold | 转写详情、人物档案、设置区域标题 |
| `FontSize.Page` / `Text.Heading.Page` | 24，SemiBold | 应用主标题 |
| `LineHeight.Body` | 22 | 多行说明和转写阅读，按 TextBlock 使用 |
| `LineHeight.Caption` | 21 | 提示文字 |

不用全大写、字距装饰、过多粗体或额外等宽字体。时间、计数列右/中对齐并保持稳定列宽；转写正文靠左并换行。文本内容优先换行；文件名、来源等长单行可使用省略号并保留 Tooltip。Tooltip 不能代替可见字段名。

## 6. 间距、尺寸与结构

| 键 | 建议值 | 用途 |
|---|---|---|
| `Spacing.Xs` | 4 | 标题与紧邻补充文字 |
| `Spacing.Sm` | 8 | 控件间距、标签与字段 |
| `Spacing.Md` | 12 | 操作组与说明、面板内部小间隔 |
| `Spacing.Lg` | 16 | 内容组内部间隔 |
| `Spacing.Section` | 24 | 独立分组或左右栏间隔 |
| `Padding.Window` | `24,20` | 主窗口外边距 |
| `Padding.Page` | `20` | 每个选项卡的内容边距 |
| `Padding.Panel` | `16` | 有明确边界的分组 |
| `Padding.Control` | `12,7` | 普通按钮/输入水平与垂直内边距 |
| `Control.MinHeight` | 36 | 普通按钮、单行输入、下拉框 |
| `Control.Compact.MinHeight` | 32 | 工具栏确实需要紧凑时；不与同排36混用 |
| `DataGrid.Row.MinHeight` | 44 | 单行表格；多行内容允许自动增高 |
| `DataGrid.Header.Height` | 38 | 表头 |
| `Tab.Padding` | `18,10` | 四个主选项卡 |
| `Radius.Control` | 4 | 自定义按钮边框，不强行改变系统输入模板 |
| `Radius.Panel` | 6 | 提示、浅分组 |
| `Border.Control.Thickness` | 1 | 普通可交互边界 |
| `Border.Focus.Thickness` | 2 | 焦点指示，不使布局位移 |

控件样式不携带通用外边距；页面容器负责间距，避免原默认 Button/TextBox Margin 与局部 Margin 叠加。工具栏统一同高、同基线，长操作组使用 WrapPanel 换行。标题、操作、筛选、主要内容、状态说明按稳定顺序排列。

窗口保留当前 `1320×880`、最小 `1050×700` 约束，不机械使用网页断点。设置保留双栏和页面内纵向滚动；转写保留句子表格与右侧编辑区；人物保留人物表与样本区。主内容区使用 `*` 分配可用空间、工具与说明使用 `Auto`。嵌套滚动仅保留确有独立阅读需要的编辑器、表格与设置区。

表格不可为了“没有横向滚动”而隐藏列或压到不可读。长文本列分配剩余宽度并换行；必要时保留原生水平滚动。固定按钮不得遮住滚动内容。最小窗口、100%/125%/150% Windows 缩放时均需实机检验。

## 7. 组件与状态

### 7.1 按钮

| 变体 | 默认 | Hover | Pressed | Disabled |
|---|---|---|---|---|
| `Button.Primary` | Accent / 白字 | Accent.Hover / 白字 | Accent.Pressed / 白字 | Disabled 背景/文字/边框 |
| `Button.Secondary` | Surface / 墨色 / Control 边框 | Surface.Hover | Surface.Pressed | 同上 |
| `Button.Danger` | Danger 浅底 / Danger 字与边界 | 轻加深同色浅底 | 继续加深；不位移 | 同上 |

同一个连续操作组只强调一个主要动作。按当前工作流选择主要操作，主次仅改变视觉权重，不改变事件、默认可用条件和行为。删除人物、移除声音样本等已有破坏性操作使用危险样式；既有确认机制保持原义。

焦点是独立叠加状态：启用控件在 Hover/Pressed/Selected 时仍须看得到键盘焦点。建议沿用 WPF `FocusVisualStyle`，或在模板内使用不影响尺寸的焦点层；不得设为空。优先级为禁用 → 已有忙碌/不可用状态 → 按下 → 悬停 → 默认，但焦点不被前三种普通颜色状态覆盖。忙碌仅使用现有 `Activity`/文字/IsEnabled 结果，不增设动画或状态机。普通按钮沿用系统指针；只有链接使用 Hand。

### 7.2 输入与选择

- TextBox、PasswordBox、ComboBox 共用字体、单行高度和边界色；PasswordBox 的垂直对齐与其他字段一致。
- 原生文本选择、IME、复制粘贴、下拉键盘与 PasswordBox 安全行为均保留；不为统一外观替换控件类型。
- Normal：Surface + Border.Control；Hover：边框 Accent；Focus：可见 Focus 层；Disabled：显式禁用资源。只读字段要与禁用区分，允许现有复制行为。
- 使用现有校验结果展示错误，若已有 `Validation.HasError` 则复用，错误同时保留文字说明。此规范不授权新增校验或改错误触发时机。
- 搜索录音、新人物姓名、片内起止等字段须有可见标签或紧邻明确文字，Tooltip 为补充。由视图设置 `AutomationProperties.Name` / `LabeledBy`，保持控件身份和逻辑不变。
- CheckBox、ComboBox 的勾选/下拉/选中语义交由原生控件完成，不伪装为网页开关或标签组。

### 7.3 选项卡、表格与展开区

- TabControl 保留四项顺序与 Header 文字。未选项使用 Surface.Subtle；当前项使用白底、墨色半粗体和青绿边缘/下划线，不能只靠颜色区分。保留标准方向键、Ctrl+Tab 和 Tab 导航。
- DataGrid 维持原有可选、只读、整行选择、多选、双击、列绑定与虚拟化行为。表头白/浅底、墨色半粗体；行分隔用 Border.Subtle；选中行用 Selection 三色；悬停低于选中权重。
- DataGrid 失焦后仍能识别选中行，不能把选中刷完全清空。焦点单元格与选中行区分，不能关闭原生焦点可见性。
- 字段内容不作全表居中；名称/正文/来源左对齐，时间与计数保持一致。文本单元格统一内边距，避免每列任意设置 Padding。
- Expander 沿用箭头与展开/折叠语义，标题对齐组标题；只统一间距和字色。

### 7.4 提示、空白与进度

- 信息、成功、警告、错误都用文字承载含义。现有全局发送说明使用 Info 色对，内边距12，圆角6。
- 保留原隐私/发送/推测/不确定等说明的关键范围与条件；在不改含义的前提下通过标题、换行、位置增强可读性。
- 空表内容使用现有起步说明或详情标题引导，不伪造录音、人物或完成数量，不推断“没有数据”等同“扫描完成”。
- 现有底部状态栏与 Activity 保持稳定位置和预留空间，不让状态变化把表格推移；不改进度含义或队列逻辑。
- 不新增图标包。已有文字按钮足够明确时不加图标；需要图形提示时仅用现有原生资源或简单 WPF Geometry，图形必须有文字/可访问名称，不用 emoji 作结构图标。

## 8. 四个视图的应用重点

| 视图 | 统一重点 | 必须保留 |
|---|---|---|
| 录音 | 操作栏同高；搜索与筛选有明确标签；表格和首次使用说明层次清晰 | 原六个操作、Ctrl/Shift多选、全部状态筛选项、扫描摘要、底部状态 |
| 转写详情 | 标题与刷新对齐；阅读表格与修订侧栏分区；节标题统一16；导出组一致 | 原试听/重匹配/四种导出、正文修订/恢复、人物范围与锁定、声音注册、片段错误处置 |
| 人物 | 左人物、右资料与样本的边界清楚；姓名/合并操作对齐；删除/移除危险样式 | 新建/改名/合并/删除/备份、样本试听/停止/移除、来源说明 |
| 设置 | 双栏标题20、次级标题16；所有字段同高；路径选择按钮不挤压文字；底部保存条稳定 | 所有参数与默认值、安装/取消下载、导入和许可链接、密钥管理、原数据与识别说明 |

## 9. 实现与验收注意

先集中 token 与样式，再在四视图消除重复硬编码；样式重构与业务逻辑分开。仅新增语义资源不能证明控件实际使用了它们，需检查模板状态是否覆盖样式值。

验收至少覆盖：四页可见性；默认/悬停/按下/焦点/禁用/选中；文本输入和中文IME；键盘Tab与原生表格选择；最小窗口和系统缩放；长文件名、长转写、多行说明；已有忙碌、错误、空白状态。高对比需要单独运行检查，必要时由系统画刷覆盖品牌画刷。没有实际证据的场景写为待验证，不能用色值计算或静态XAML检查代替。

以上为设计研究交付，不含生产代码更改。
