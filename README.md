# eraN (EraTrans v2 — AI-Agent Native ERA Localization)

专为 AI Agent 设计的全新一代 ERA (Emuera) 游戏汉化框架，基于 .NET 10 + SQLite + `Emuera.Core` AST 架构：

- **`EraTrans.Core`**：Agent 原生数据模型（`TextHash` 内容指纹、`TranslationTier (L0–L3)`、`BranchPath` 折叠条件栈、`CsvField` 语义、`TranslationLinter` 静态格式与术语一致性校验）。
- **`EraTrans.Emuera`**：基于 `Emuera.Core` AST 与调用图的可达性分层提取器及写回器（原生支持 UTF-8 / Shift-JIS / UTF-16 LE & BE，保留核心系统变量下标 CSV 表）。
- **`EraTrans.Store`**：单一 SQLite WAL 存储引擎（入库自动去重、写回自动传播、CSV 术语表自动同步与注入、提交时统一执行格式强校验与术语一致性检查）。
- **`EraTrans.Host`**：CLI + Stdio MCP Server（`init` / `stats` / `next-ir` / `commit-ir` / `translate` / `export` / `apply` / `verify` / `lint` / `glossary-list` / `glossary-set` / `run-batch` / `mcp`），统一采用极简 **Pruned-IR** 协议（2 位字母数字短 ID + `[GLOSSARY]` + `[CONCAT_GROUP]` + 分支上下文栈），支持 CSV 先行锁定术语、并发批量机翻与实时进度输出。
- **`EraTrans.v2.Tests`**：核心哈希、AA 噪点过滤、占位符/HTML/术语一致性校验、UTF-16 解码写回、Pruned-IR 分块与并发调度单元测试。

## 快速开始

- **外部 AI Agent（Cursor / Claude Code / Codex / Gemini CLI）**：仓库根目录已内置 `.mcp.json` 与 `AGENTS.md`，打开仓库即可通过 `eratrans` MCP 服务按“CSV 术语先行（`eratrans_next_ir`）→ L1/L2/L3 分层翻译（`eratrans_commit_ir`）→ `eratrans_apply` / `eratrans_verify` 导出校验”流程开箱即用。
- **无人值守批量翻译**：使用 `eratrans translate --db eratrans.db --tier L1_CoreSkeleton --api-base ... --api-key ... --model ... --concurrency 4`（支持 `--dry-run` 与 `--no-csv-first`）。
