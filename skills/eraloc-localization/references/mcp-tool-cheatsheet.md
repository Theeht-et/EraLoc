# EraLoc MCP 工具速查与常见故障处置

> 注：旧版 `eraloc_verify` 与 `eraloc_lint` 已统一合并至 `eraloc_test`，请勿寻找或调用旧工具名。

## 1. 按阶段分组的工具流

| 阶段 | 核心工具 / 动作 | 说明 |
| :--- | :--- | :--- |
| **准备与提取** | 初始化 / 提取类工具 | 扫描 `CSV/` 与 `ERB/`，建立翻译库与索引 |
| **术语统一** | 术语提取 / 查询 / 更新工具 | 先行确认角色名、系统属性译名，保证全局一致性 |
| **交互式直翻** | `eraloc_next_ir` → `eraloc_commit_ir` | 领取 IR 批次、校验并提交译文（遵守租约超时） |
| **并发批翻** | `eraloc_auto_translate` | 使用外部兼容 OpenAI API 并发执行 IR 批次翻译 |
| **无租约文件包** | `eraloc_export_pending` → `eraloc_import` | 导出 AST 骨架 `*.ast.txt`、`_idmap.json` 与 `_manifest.json`，支持扁平 `{"ID":"zh"}` 批量校验入库（配合 `eraloc_lint` 独立检错） |
| **写回与测试** | `eraloc_apply` → `eraloc_test` | 写回译文并运行 Lint + 结构 + 无头 Emuera 三阶段测试 |

## 2. 常见报错处置

1. **`eraloc_commit_ir` 校验拒绝**
   - 检查报错条目是否丢失或篡改了 `%...%`、`{...}`、`\@...\@` 占位符。
   - 检查行数或分段结构是否与原文 IR 一致，修正后重新提交该批次。
2. **租约过期（Lease Expired）**
   - 单次翻译耗时过长会导致批次租约被释放；重新调用 `eraloc_next_ir` 获取最新批次即可，不要强行提交过期批次。
3. **`eraloc_test` Stage 3 报错**
   - **`RUNTIME_ERROR`**：多由译文破坏了 ERB 语法、引号未闭合或表达式插值损坏引起，需回溯对应文件修复后重新 `eraloc_apply` + `eraloc_test`。
   - **`RUNTIME_BASELINE_UNIMPLEMENTED`**：已确认日文原版基线同样触发 `未実装`，属于原作遗留问题，无需为了消除该警告而回滚合法译文。
4. **`PRINTC_OVERFLOW`**
   - 对应选项/按钮译文视觉宽度超出 `PRINTC` 固定列宽，精简译名用词后重新提交并写回测试。
