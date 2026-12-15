# Emuera 语法与本地化常见陷阱

## 1. 必须原样保留的语法结构

翻译 IR 文本时，以下结构属于脚本逻辑或格式化占位符，**严禁翻译、删改或调换变量名**：

- **变量/表达式插值**：`%CALLNAME:TARGET%`、`%ABLNAME:LOCAL%`、`%RESULTS%`、`%TOSTR(LOCAL)%`
- **大括号表达式**：`{LOCAL}`、`{BASE:体力}`
- **内联条件三目表达式**：`\@ 条件 ? 真分支 # 假分支 \@`
  - 仅可翻译 `?` 与 `#` 之间、`#` 与 `\@` 之间的自然语言文本；条件表达式部分与 `\@` / `?` / `#` 定界符必须保持原样。
- **格式控制与标签**：`<br>`、颜色/字体控制标签、对齐标记等。

## 2. 排版与宽度限制

- **`PRINTC` / `PRINTFORMC` 列宽限制**：
  - Emuera 按半角字符宽度计算对齐（全角汉字/假名通常占 2 宽度，ASCII 占 1 宽度）。
  - 译文过长会触发 `eraloc_test` Stage 1 的 `PRINTC_OVERFLOW` 警告或导致菜单错位，应尽量将指令/选项译名控制在接近原文视觉宽度的范围内。
- **对齐空格补偿**：
  - `eraloc_apply` 会自动运行 3-Pass `AlignmentPaddingCompensator` 补偿前导空格、内部列对齐空格与行内打印尾随空格；翻译时无需手动塞入大量全角/半角空格凑对齐，但应保留原文中的明显分隔符（如 `:`、`/`、`|`）。

## 3. CSV 与静态符号联动边界

- 涉及 `ABL.csv`、`TALENT.csv`、`ITEM.csv`、`CFLAG.csv` 等系统 CSV 时，ERB 脚本常通过日文原名作为 Key 进行索引（如 `GETNUM(TALENT, "恋慕")`、`TALENT:処女`）。
- 写回阶段统一通过 `SymbolLinkageRewriter` 将系统 CSV 与 ERB 下标下沉为数字索引并同步逻辑比对；被 `TRYCALLFORM`/`CALLFORM` 拼接函数名锁定的 `CSTR` 槽位会在扫描阶段自动跳过，避免破坏动态跳转。
