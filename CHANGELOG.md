# 更新记录

## 0.6.1 - 2026-12-22

### 修复

- 优化窄屏与高缩放笔记本（如 1024px 逻辑宽度）下右侧 AI 助手抽屉的自适应展开阈值（最低 760px、宽度弹性 320–440px），解决小屏点击无法展开抽屉及 Windows CI 冒烟失败问题。
- 为非 Windows 平台（Linux / macOS）的 `LocalAiSecretStore` 增加原生 `AES-256-GCM` 密钥加密存储（配合 `0600` 用户私有密钥文件），替代明文回退并修复 Ubuntu CI 单测失败。

## 0.6.0 - 2026-12-21

### 内置论文 AI 写作助手（DeepSeek-V4.1-Flash 原生接入）

- 新增独立「设置」工作区，原生对接 DeepSeek 官方 API（默认 `deepseek-flash` / DeepSeek-V4.1-Flash，支持 `deepseek-v4-pro` 及任意 OpenAI 兼容接口）；API Key 仅使用 Windows DPAPI 加密存储在当前用户本机目录，支持环境变量回退与一键连接测试，绝不写入论文项目文件。
- 构建纯 .NET 流式 Agent 引擎（`Thesis.Application.Ai`）：完整实现 DeepSeek 深度思考模式（`thinking` + `reasoning_effort` + 多轮工具循环内 `reasoning_content` 严格透传）、KV 前缀缓存稳定消息布局、前缀缓存命中率与预估费用统计、流式工具参数进度回报、Doom-Loop 防死循环熔断与超长会话 LLM 语义压缩。
- 新增右侧「AI 助手」抽屉与 17 个论文领域插件工具，支持：由论文题目一键规划完整大纲、起草当前章节、按大纲启动 Planner → Writer → Academic Critic（独立答辩评审审校）流水线、编辑器选中文本行内润色/扩写/精简/纠错/转公式/转三线表、导师批注批量修订、检查页一键「AI 修复」、模板页「AI 提取学校要求」及多会话与跨会话长期记忆（术语表/研究目标/审稿偏好）。
- 所有 AI 写回均以行级红绿高亮 Diff 提案呈现，支持展开完整对比、逐块勾选及卡内就地微调；应用前强制执行目标 SHA-256 冲突检测、LaTeX 语法校验与 `thesis-native` 原稿保护防火墙，并自动生成历史检查点与大纲撤销快照。

### 真实文献依据与版面闭环诊断

- 新增项目本地文献库（复用内置 `PdfPig`，零新增依赖）：支持导入 PDF、BibTeX（`.bib`）、TXT 与 Markdown 文献（SHA-256 自动去重），内置中英文双语检索与自动 GB/T 7714 引文生成。
- 新增本机知网 CLI（`ExquisiteCore/cnki-search`）串行安全桥接：在「文献库与知网检索」窗口及 Agent 对话中可直接检索中国知网真实论文、获取详情与免登录官方 GB/T 7714-2025 引文并一键收藏入库或加入参考文献，触发风控时透明反馈且严禁编造文献。
- 新增 `get_layout_audit` 只读工具与「版面诊断」入口，将已导出校样 PDF 的真实越界与版面审计结果回传 Agent，辅助提出针对性精简或表格调整提案。

### 原生富文本与对象编辑器升级

- 重构 WinUI 3 `RichEditBox` 正文排版：支持可调基础字号（默认 `15pt`，`12–26pt` 持久化）、`1.65` 倍行距、`8pt` 段后距与分级标题视觉字号；切换章节时完整重置默认字符与插入点格式，消除标题样式残留；以线性 `CharacterFormat` 扫描取代递归二分扫描并移除按键期全量 JSON 序列化，显著提升长章节输入流畅度。
- 新增行首 Markdown 快捷排版（`#` / `##` / `###` / `-` / `1.` + 空格）、`Tab` / `Shift+Tab` 列表层级缩进、`Ctrl+0/1/2/3` 标题切换、`Ctrl+E` 行内代码、`Ctrl+Shift+X` 删除线、`Ctrl+Shift+Space` 清除格式、粘贴自动清理外部脏样式、`A- / A+` 字号缩放以及实时本节/选区/全文字数统计。
- 升级对象卡片与编辑弹窗：支持双击编辑与一键「AI 优化」；表格编辑弹窗支持粘贴导入 Markdown 管道表及 Excel/CSV 数据；公式编辑弹窗新增常用 LaTeX 快捷符号栏。

### 验证

- 完整解决方案（`Thesis.slnx` 含 WinUI 3 GUI）与跨平台 CLI（`Thesis.Cli.slnf`）Release 构建均 0 警告、0 错误通过。
- 353 项并行自动化单元测试通过（含 DeepSeek SSE/Thinking/Tool-Loop、DPAPI 密钥保护、KV 前缀缓存稳定、PDF/BibTeX 双语检索、CNKI 桥接、PDF 版面审计、Academic Critic、LLM 语义压缩与行级 Diff 分块勾选回归）。
- WinUI 3 桌面实机 UI 冒烟测试 45 项通过（含设置页与 AI 助手抽屉实机校验）。
- `profile-viewer` Node 单元测试通过。

## 0.5.0 - 2026-12-21

### 架构分层与引擎优化

- 下沉 `Thesis.Cli` 中 8 个核心业务/校验/演练/终审/目录/画像与 `finalize-all` 编排模块至 `Thesis.Application` 与 `Thesis.Profile`，拆分 `ThesisCli` 为独立命令模块，保持 CLI 命令与 JSON 契约向后兼容。
- 彻底移除旧 Python PDF 审计脚本（`audit_layout.py` 与 `tests/layout/`），统一使用内置纯 .NET（PdfPig）版面审计与强类型 `LayoutManifest`，旧 `render.json` 中的 `pythonPath` 字段继续兼容并自动忽略。
- 修复 `OpenXmlTemplateApplicator.Apply` 原地污染 `plan.ContentWidthTwips` 的缺陷，将多次重复 DOCX 开关压缩合并为单次包内 `OpenXmlCompatibilityRepair.NormalizeAll`。
- 拆分 `OpenXmlMicroEditor` 与 `ThesisDocumentGenerator` 超大文件，缓存 `ThesisJson` 严格序列化配置并统一 `ThesisJson.Clone<T>`，将高频热路径正则全面升级为 `[GeneratedRegex]`。

### 学术公式与写作工作台

- 增强 LaTeX → OMML 学术公式解析器及 WinUI 原生公式预览，新增支持 `\left...\right` 可伸缩定界符、大型运算符上下限（`\sum`/`\prod`/`\int` 等）、上装饰与划线（`\hat`/`\bar`/`\vec`/`\overline`/`\underline`）、矩阵与分段/多行方程组（`matrix`/`pmatrix`/`bmatrix`/`cases`/`aligned`）、`\binom` 与常用数学字体/符号。
- 改进内容预检页：直接校验正文与 Markdown 中的 LaTeX 公式语法，修复过时的“源码保留”警告并消除重复 Markdown 解析。
- 优化 `WorkspaceViewModel` 与 `MainWindow` 资源生命周期（实现 `IDisposable` 统一释放定时器、取消令牌与信号量），使用零序列化结构块比较和无分配全文字符统计替代高频 JSON/Markdown 序列化。
- 为 `profile-viewer` 补齐 JSON 搜索结果点击定位交互。

### 稳定性、安全与工程门禁

- 修复 `ProjectPackage.Import` 目标目录带尾部路径分隔符时的误判 Bug，并增加逐条目流式解压字节上限防护（防 Zip Bomb）。
- 打通外部渲染与 Office COM worker 进程的 `CancellationToken` 取消链路，动态对齐全局 COM 互斥锁等待超时；修复 `WpsComAutomationHost` 子 COM RCW 对象泄漏并统一全仓库 Office ProgID 检测。
- 修复 `ProjectHistoryStore.ClearRecovery` 缺失目录异常，并为 `.thesis/history`、`.thesis/sources`、`.thesis/jobs` 增加滚动保留淘汰上限。
- 新增 `.editorconfig` 并在 `Directory.Build.props` 启用 `latest-recommended` 级 Roslyn 静态分析，全解决方案达到 0 警告构建。
- 将 `TestCatalog` 静态注册的 241 项回归用例全面迁移为标准、可并行执行的 xUnit 测试类，测试耗时从 13 秒降至 1 秒。

### 验证

- 完整解决方案（含 WinUI 3 GUI）Release 构建通过（0 警告、0 错误）。
- 342 项并行自动化单元测试通过（含新增公式 OMML OpenXML Schema 校验、版面审计与加固回归测试）。
- 桌面实机 UI 冒烟测试 43 项通过（0 警告）。
- `profile-viewer` Node 单元测试通过。

## 0.4.0 - 2026-11-18

### 模板套版与导出

- 改进目录样式、数字样式 ID、章节区域和模板示例内容的识别。
- 改进封面题目、声明、结论、致谢和其他尾部章节的格式样本选择。
- 识别模板页脚中的静态罗马数字和阿拉伯数字，并在安全条件下转换为动态页码域。
- 修复分节页码连续性、页码格式继承和共享页脚复制问题。
- 导出前整理重复/孤立书签 ID、VML 图形 ID，并保留编号列表兼容性声明。

### 写作工作台

- 主编辑区继续使用原生富文本，Markdown 保留为导入、导出和转换功能。
- 导出入口区分“导出校样（DOCX 和 PDF）”与“仅生成未分页 DOCX”。
- 大纲增删、移动、撤销和删除前后同步编辑器内容，减少结构操作覆盖正文。
- 改进保存状态、导出取消状态、窄窗口分屏预览和侧栏布局。
- 检查页增加空正文、待替换标题和未配置学校内容要求的明确提示。

### 验证

- 327 项自动化测试通过。
- 完整解决方案构建通过。
- 桌面冒烟测试 43 项通过。
- 使用 WPS 实际复验 38 页、74 页和 27 页样本，结构与版式检查通过。
