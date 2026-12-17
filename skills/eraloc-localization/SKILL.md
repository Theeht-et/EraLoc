---
name: eraloc-localization
description: 当使用 EraLoc MCP 工具对 Emuera（Era 系列）日文游戏进行文本提取、术语表构建、IR 批次翻译、写回及 eraloc_test 运行时验证时使用。
---

# EraLoc 游戏本地化工作流

本 Skill 规范了通过 EraLoc MCP 工具汉化 Emuera（Era 系列）游戏的标准流程，确保占位符零破坏、术语前后一致，并通过无头 Emuera 运行时验证。

## 1. 启动前准备

1. **确认目录边界**：
   - 明确**待汉化游戏目录**（工作目录，包含 `CSV/`、`ERB/`）。
   - 询问或确认是否存在**日文原版基线目录**（`baselineDir`）。保留原版基线用于在 `eraloc_test` Stage 3 中对照区分“原作自带的 `未実装` 错误”与“翻译引入的回归错误”。
2. **禁止直接手改脚本**：所有提取、翻译、写回与验证优先通过 EraLoc MCP 工具完成，不要绕过 IR 协议直接用文本编辑器批量替换 `ERB/` 或 `CSV/`。

## 2. 四阶段标准流水线

### 阶段一：初始化与提取
- 调用初始化与提取工具扫描游戏目录，建立本地翻译数据库与源文件索引。
- 若游戏存在特殊编码（如 Shift-JIS / UTF-8）或子目录结构，先确认提取结果无乱码后再进入下一阶段。

### 阶段二：术语表先行（Glossary First）
- 在翻译正文前，**优先处理高频专有名词与系统术语**：
  - 角色名与称呼（`Chara*.csv` 的 `NAME` / `CALLNAME`）
  - 系统属性与道具（`ABL`、`TALENT`、`ITEM`、`EXP`、`MARK`、`BASE` 等）
- 锁定核心术语译名后再推进正文批次，避免长文本翻译过程中出现同一角色或属性译名漂移。

### 阶段三：IR 批次翻译（三选一，避免混用冲突）

根据当前任务模式选择一种翻译路径，切勿同时并发混用导致租约（Lease）或进度冲突：

- **模式 A：当前对话 Agent 直翻（高精度 / 交互校对）**
  1. 调用 `eraloc_next_ir` 领取待翻译批次（注意批次租约有效期）。
  2. 严格遵循 Emuera 语法约束翻译每条 IR（占位符与标签规则见 `references/era-syntax-pitfalls.md`）。
  3. 调用 `eraloc_commit_ir` 提交译文。若门禁校验失败，根据返回的诊断信息精确修复对应条目后重提，**不要跳过校验**。
- **模式 B：外部 LLM 并发批翻（大规模全量推进）**
  1. 确认外部 API 配置与并发参数后，调用 `eraloc_auto_translate`（内部共享同一套 `PrunedIrProtocol` 与租约机制）。
  2. 可使用文件前缀过滤分模块推进，完成后再对关键剧情或报错条目人工复核。
- **模式 C：无租约文件包批翻（多子代理并发 / 直接编辑 JSON）**
  1. 调用 `eraloc_export_pending`（`outPath` 设为独立工作目录，ERB 文件需传 `gameDir`，建议加 `clean: true`）导出基于 `Emuera.Core` 启动器 AST 的精简骨架（`*.ast.txt`）、乱序短编号映射 `_idmap.json` 及 `_manifest.json` 索引。
  2. 在导出的 `.json` 中直接填写 `"translation"`（留空 `""` 会自动跳过）。
  3. 按 `*.ast.txt` 内的乱序短编号提交扁平 `{"ID":"zh"}` JSON，调用 `eraloc_import` 自动查表 `_idmap.json` 校验并入库（自动跳过 `_manifest.json`、`_idmap.json` 与空译文），可随时用 `eraloc_lint` 独立校验全库，再用 `export-pending` + `clean: true` 清理已完成文件。

### 阶段四：写回与三阶段验证（强制门禁）
1. 调用 `eraloc_apply` 将已提交的译文写回游戏目录（非 `.csv` 文件会自动应用 3-Pass 对齐补偿，核心系统 CSV 与 ERB 下标通过零 `.als` 数字下沉联动）。
2. **必须运行 `eraloc_test`**（若具备原版基线，务必传入 `baselineDir`）：
   - **Stage 1（Lint）**：检查 `PRINTC_OVERFLOW`（列宽溢出）、`BUTTON_EXPANSION`、`PROSE_ANOMALY`。
   - **Stage 2（结构校验）**：检查标签、占位符与语法结构完整性。
   - **Stage 3（无头 Emuera 运行时）**：
     - 出现 `RUNTIME_ERROR` 必须定位并修复译文问题；
     - 若报告为 `RUNTIME_BASELINE_UNIMPLEMENTED`（`warning`），说明原版日文基线同样触发 `未実装`，可记录但不阻断交付。
3. 修复全部错误后，重新执行 `eraloc_apply` 与 `eraloc_test` 直至通过。

## 3. 按需参考资料
- 遇到占位符、条件表达式或排版宽度报错时，阅读 `references/era-syntax-pitfalls.md`。
- 需要快速核对工具职责与常见错误处置时，阅读 `references/mcp-tool-cheatsheet.md`。
