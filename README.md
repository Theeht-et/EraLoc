# EraLoc（AI-Agent Native ERA Localization）

面向 Emuera / ERA 游戏的本地化工具，同时支持命令行与 AI Agent（MCP）调用，基于 .NET 10 + SQLite + `Emuera.Core` AST 构建。


## 核心功能

- **AST 语义提取与分层去重（`EraTrans.Emuera` + `EraTrans.Store`）**
  - 基于 `Emuera.Core` 真实语法树与调用图分析可达性，自动按 `L0–L3` 分层并过滤纯噪点。
  - 原生兼容 UTF-8 / Shift-JIS / UTF-16 LE & BE，自动保护核心系统变量下标 CSV 表。
  - 单一 SQLite WAL 数据库存储，入库去重、写回自动传播到所有相同出现位置。
- **专为 AI Agent 设计的 Pruned-IR 并发协议（`EraTrans.Host`）**
  - 采用极简 **Pruned-IR** 格式（2 位字母数字短编号、`[GLOSSARY]` 术语提示、`[CONCAT_GROUP]`、`IF/CASE` 分支上下文），大幅减少 Token 消耗。
  - 基于服务端 `ir_batches` 租约与 `filePrefix` 分片过滤，支持多子代理并发领批翻译不撞车。
  - 配备上下文浏览（`inspect-context`）、源码行读取（`read-source`）、未提取扫描（`scan-unextracted`）、提取诊断与误杀排查（`diagnostics`）、Agent 自定义 `CALL` 白/黑名单规则（`set-call-rules`）、文件进度统计（`progress-by-file`）、单条修正与回退（`query` / `update-text` / `reset-texts`）等 Agent 原生自愈工具。
- **严格格式门禁与无头真机校验（`EraTrans.Core` + `EraTrans.Emuera`）**
  - 提交与静态检查统一走 `TranslationLinter`（校验 `%...%`、`{...}`、`\@...@\` 平衡、`HTML_PRINT` 属性、宽度对齐与 CSV 术语一致性）。
  - 支持源码安全回写（禁止覆盖原游戏目录）、基线差分验证（`verify`）以及无头 Emuera 冒烟与批量脚本覆盖率测试（`run-batch`）。

## 快速开始

- **AI Agent（Cursor / Claude Code / Codex / Gemini CLI 等）**：仓库根目录已内置 `.mcp.json` 与 `AGENTS.md`，打开仓库即可通过 `eraloc` MCP 服务按“查看进度与术语（`eraloc_progress_by_file` / `eraloc_next_ir`）→ 并发提交与自愈（`eraloc_commit_ir` / `eraloc_inspect_context`）→ 源码回写与冒烟验证（`eraloc_apply` / `eraloc_run_batch`）”流程使用。
- **无人值守批量翻译**：使用 `eraloc translate --db eraloc.db --tier L1_CoreSkeleton --api-base ... --api-key ... --model ... --concurrency 4`（支持 `--dry-run` 与 `--no-csv-first`）。
