# 更新记录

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
