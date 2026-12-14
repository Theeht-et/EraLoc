# EraLoc 待实现增强清单（对照 EvilMask/emuera.em 启动器源码）

本文档对照仓库内集成的 `EvilMask/emuera.em`（`vendor/Emuera`）启动器源码与 EraLoc 现有本地化管线，整理出待补齐的抽取盲区、排版门禁升级与运行时覆盖能力规划。

---

## P0：抽取与标识符保护盲区

### 1. ~~补齐 `_Replace.csv` 与 `GameBase.csv` 内置 UI 字段~~（已完成）
- **现状问题**：
  - `src/EraLoc.Emuera/CsvExtractor.cs` 目前将 `_REPLACE` 列入 `SkippedCsvFiles`，但 `vendor/Emuera/Runtime/Config/ConfigData.cs`（`replaceArray`）中存在多条玩家直接可见的 UI 文案。
  - `GameBase.csv` 目前仅抽取 `タイトル`/`TITLE` 与 `作者`/`AUTHOR`，未抽取 `vendor/Emuera/Runtime/Script/Data/GameBase.cs` 支持的窗口标题与追加信息。
- **待实现内容**：
  - 在 `CsvExtractor.cs` 中有选择地抽取 `_Replace.csv` 的纯展示键（跳过数值/颜色/逻辑配置项）：
    - `お金の単位`（货币单位）
    - `起動時簡略表示`（启动 Loading 文案）
    - `システムメニュー0` / `システムメニュー1`（引擎内置标题菜单：`"最初からはじめる"` / `"ロードしてはじめる"`）
    - `時間切れ表示`（超时提示 `"時間切れ"`）
  - 在 `GameBase.csv` 中补齐抽取：
    - `ウィンドウタイトル`（窗口标题栏）
    - `追加情報`（游戏简介）
  - 将上述条目归入 `L1_CoreSkeleton`（开局即见）。

### 2. ~~支持 `.erh` 头文件中的文本常量（`ErhLoader.cs`）~~（已完成）
- **现状问题**：
  - `Emuera` 在加载 `ERB/` 前会先通过 `vendor/Emuera/Runtime/Script/Loader/ErhLoader.cs` 解析所有 `*.erh`（`#DEFINE` 宏与 `#DIMS` 全局字符串常量）。
  - EraLoc 目前仅扫描 `*.erb` 与 `*.csv`，完全未处理 `.erh`，导致部分游戏在头文件中定义的菜单标题、常量提示语漏抽。
- **待实现内容**：
  - 在 `AstExtractor` 中增加 `.erh` 扫描（或通过 `idDic` / 头文件词法扫描提取 `#DEFINE` 与 `#DIMS` 字符串字面量）。
  - 严格结合 `StringSafetyGraphAnalyzer` / `AstDataflowAnalyzer` 的逻辑键锁（`KEY_SINK`），确保仅抽取纯显示用途常量，不破坏用于下标或条件比对的宏定义。
  - 在 `SourceWriteBack` 中确保 `.erh` 也能按精确 UTF-8 span 写回。

### 3. ~~识别与保护 `*.erd` 自定义变量下标定义（`ConstantData.cs`、`ErhLoader.cs`）~~（已完成）
- **现状问题**：
  - `emuera.em` 支持在 `ERB/` 目录下放置 `*.erd` 文件（格式同 `ABL.csv` / `TALENT.csv`，用于定义用户自定义数组的字符串下标名）。
  - EraLoc 目前只扫描 `CSV/*.csv`，未识别 `*.erd`。
- **待实现内容**：
  - 将 `*.erd` 纳入术语表与标识符保护表（`CoreIdentifierCsvTables` 等效保护），防止后续扩展抽取时将其下标名当作普通显示文本误改，导致脚本索引失效。

---

## P1：门禁与排版对齐升级

### 4. ~~动态读取 `emuera.config` 的 `PRINTC` 宽度与行宽上限（`ConfigData.cs`）~~（已完成）
- **现状问题**：
  - `TranslationLinter` 当前硬编码 `DefaultMaxPrintCWidth = 28`，而不同游戏会在 `emuera.config` 中自定义 `PRINTCの文字数`（`PrintCLength`，默认 `25`，大型游戏常调至 `30`–`40`）与 `PRINTCを並べる数`（`PrintCPerLine`，默认 `3`）。
- **待实现内容**：
  - 解析目标游戏目录下的 `emuera.config`（兼容日文键与 `emuera.em` 英文键），读取 `PrintCLength` 与 `PrintCPerLine`。
  - 在 `PrunedIrProtocol`（`[ALIGN_C:MAX<N>]`）、`eraloc_lint` 与 `eraloc_run_batch`（默认 `maxLineWidthChars = PrintCLength * PrintCPerLine`）中优先采用该游戏的真实配置，降低误报/漏报。

### 5. ~~`apply` 回写阶段的字体配置检测与适配（`ConfigCode.FontName`）~~（已完成）
- **现状问题**：
  - 原版日文游戏通常在 `emuera.config` 中固定 `フォント名` 为 `ＭＳ ゴシック`。写回简体中文后，在部分环境会触发字体回退，引起等宽错位或生僻字缺字。
- **待实现内容**：
  - 在 `ApplyWorkflow` / `eraloc_apply` 中检测目标 `emuera.config` 的字体设置，在报告中给出提示，或提供可选参数允许写回时切换为中文字体。

---

## P2：运行时覆盖层与 GUI 接入

### 6. ~~`HTML_PRINT` 节点级拆解与 `title` 悬停提示（`OverlayConsoleOutput.cs`、`AstDataflowAnalyzer.cs`）~~（已完成）
- **现状问题**：
  - `emuera.em` 的 `HTML_PRINT` 与 `EE_TOOLTIP拡張` 支持 `<button value='...' title='悬停提示'>文本</button>`。
  - 当前 `OverlayConsoleOutput.PrintHtml` 直接使用整段原始 HTML 字符串查表，遇到动态拼接坐标/颜色属性时极易失配；同时 `title='...'` 悬停文本尚未做专门抽取与局部替换。
- **待实现内容**：
  - 借鉴 `emuera.em` 的 HTML 标签解析逻辑，在 `AstExtractor` 中额外抽取 `<... title='...'>` 的悬停提示文案；在 `OverlayConsoleOutput` 中按“可见文本节点 + `title` 属性”分段查表替换，提升运行时覆盖命中率。

### 7. 将 `I18nOverlay` + `OverlayConsoleOutput` 接入 GUI 启动器管线
- **现状问题**：
  - 目前 `I18nOverlay` 仅挂载在无头测试宿主 `HeadlessRuntimeSession` 上用于自动化验证，尚未接入 GUI 窗口渲染。
- **待实现内容**：
  - 复用 `IConsoleOutput` 装饰器架构，为 `emuera.em` GUI 启动器提供加载 `overlay.json` 的入口，实现“原版 `.erb/.csv` 零改动 + 外挂式实时汉化”。
