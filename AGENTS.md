# AGENTS.md — EraLoc Localization Workflow

This repository provides **EraLoc** (`eraloc`), an AI-Agent-native localization engine for ERA (Emuera) games built on `.NET 10 + SQLite + Emuera.Core AST`.

When acting as a localization agent via the `eraloc` MCP server (configured in `.mcp.json`) or CLI, follow the unified workflow below.

---

## 1. Setup & Initialization

1. Build or verify the project once if needed:
   ```bash
   dotnet test EraLoc.sln --configuration Release
   ```
2. Initialize (or refresh) the SQLite localization database from the target game directory:
   - MCP: `eraloc_init` with `{"gameDir": "<path-to-game>", "dbPath": "eraloc.db"}` (auto-seeds matching terms and exact `Pending` entries from the built-in ERA dictionary unless `seedBuiltinGlossary: false`; use `eraloc_glossary_seed` on existing DBs)
   - CLI: `dotnet run --project src/EraLoc.Host -- init --game "<path-to-game>" --db eraloc.db`
3. Inspect progress and existing glossary terms:
   - `eraloc_stats` (`dbPath`)
   - `eraloc_progress_by_file` (`dbPath`, optional `tier` / `groupDepth` / `onlyPending`) to plan `filePrefix` sharding
   - `eraloc_glossary_list` (`dbPath`, `onlyTranslated: true`)
   - `eraloc_diagnostics` (`dbPath`, optional `includeL0: true`) to review persisted extraction diagnostics (`TopUnresolvedCalls`, `LogicKeyLockedCount`, `ActiveCallRules`) and `Ignored`/`L0` entries
   - If `TopUnresolvedCalls` lists custom print/menu helpers (e.g. `ASK_MULTI`, `COLOR_PRINT`) or internal logic helpers (e.g. `FUCK`), inspect their definitions with `eraloc_read_source` and persist `Allow`/`Block` rules via `eraloc_set_call_rules` (passing `gameDir` to re-extract immediately).

---

## 2. Standard 3-Phase Translation Protocol (Pruned-IR + Server-Side Batch Lease)

### Phase 1: Translate CSV Glossary Terms First
CSV tables (`Abl.csv`, `Talent.csv`, `Train.csv`, `Item.csv`, `Flag.csv`, `Chara*.csv`, etc.) define core game terminology. Translating them first locks terminology before ERB dialogue/UI translation begins.

1. Lease the next chunk (CSV terms are prioritized automatically before ERB in each tier):
   - MCP: `eraloc_next_ir` with `{"tier": "L1_CoreSkeleton", "maxEntries": 80}` (returns `BatchId` and `IrPrompt`; no external `idMap` needed)
   - CLI: `dotnet run --project src/EraLoc.Host -- next-ir --db eraloc.db --tier L1_CoreSkeleton`
2. Translate concisely and consistently (keep UI/stat labels short and natural).
3. Commit via `eraloc_commit_ir` with `{"batchId": "<BatchId>", "translations": {"7A3.2A": "..."}}` (or CLI `commit-ir --db eraloc.db --batch <BatchId> --in tr.json`). Committed CSV terms automatically sync into the `glossary` table and appear in `[GLOSSARY]` hints in subsequent ERB chunks.
4. Optionally pin or adjust critical terms via `eraloc_glossary_upsert`.

### Phase 2: Translate ERB Scripts by Tier (`L1` -> `L2` -> `L3`)
Work through tiers in priority order:
1. `L1_CoreSkeleton` — Titles, main menus, system UI, core gameplay loops.
2. `L2_ReachableGameplay` — Reachable commands, shops, training, events.
3. `L3_BulkContentAndKojo` — Character dialogue (`KOJO`) and bulk flavor text.

For each chunk:
1. Call `eraloc_next_ir` with `{"tier": "<Tier>", "maxChars": 12000, "maxEntries": 80}` (optionally pass `filePrefix` such as `"ERB/KOJO/"` to shard work across parallel subagents without overlap).
2. Translate every `[7A3.2A]` / `[7A3.B9]` batch-scoped short-ID item into natural target-language prose while honoring `[GLOSSARY]` hints and branch context (`IF`/`CASE`).
3. Commit via `eraloc_commit_ir` with `batchId` and `translations` (which runs the unified `TranslationLinter.ValidateCommit` gate).
4. If any item is rejected, inspect the returned `LinterRejections` and `StoreRejectionDetails` (`Id`, `Original`, `Reason`, `RelFile`, `FuncName`, `LineNo`, `Hint`), fix the rejected IDs, and re-commit with the same `batchId` (already-accepted items are skipped automatically).
5. If a subagent aborts mid-batch (or after `allowPartial: true`), use `eraloc_list_batches` to inspect active leases and call `eraloc_release_batch` (`batchId`) to release the lease immediately for other agents.
6. To inspect surrounding translated/pending lines in a file or function (e.g. `Chara*.csv` or `KOJO`), use `eraloc_inspect_context` (`relFile` or `funcName`, optional `aroundLine`), or read raw `.erb`/`.csv` source lines directly via `eraloc_read_source` (`gameDir`, `relFile`, `aroundLine`).
7. When `eraloc_next_ir` finishes a tier (`payload: null`), check `nextAvailableTier` and `pendingByTier` in its response to advance directly to the next tier.
8. To audit unextracted Japanese ERB lines (`CALL` args, `RESULTS`/`LOCALS`/`CSTR` assignments, multiline `{ ... }` blocks, concatenated `PRINTBUTTON`), call `eraloc_scan_unextracted` (`gameDir`, `dbPath`) and decide whether to patch or ignore them.
9. To fix, rescue (`Ignored` -> `Pending`/`Translated`), or re-queue entries, use `eraloc_query_texts`, `eraloc_update_text`, and `eraloc_reset_texts` (`Verified` entries are protected unless `includeVerified: true`).

### Strict Rules (Never Violate)
- **Preserve all placeholders verbatim**: `%...%` (e.g. `%CALLNAME:TARGET%`, `%TOSTR(LOCAL)%`), `{...}` (e.g. `{LOCAL}`, `{0}`), and `\@...\@` inline conditionals. Never translate variable names, alter delimiter counts, or invent new placeholders.
- **Keep formatting & HTML structure intact**: Preserve line structure, ERA escape sequences (`\%`), and `HTML_PRINT` tags/locked attributes.
- **Respect `[GLOSSARY]` hints**: Match established CSV terminology for abilities, talents, items, and character names.

### Alternative Lease-Free Workflow: Agent File-Set Mode (`export-pending` -> `import` -> `lint`)
For multi-agent parallel translation or direct file editing without lease timeouts:
1. Export pending entries as launcher-AST skeletons (`*.ast.txt`) with scrambled unambiguous short IDs, `_idmap.json`, and `_manifest.json` index:
   - MCP: `eraloc_export_pending` with `{"outPath": "<work-dir>", "tier": "L1_CoreSkeleton", "clean": true}` (or `"tier": "all"`, optional `csvOnly` / `erbOnly` / `filePrefix` / `singleFile`)
   - CLI: `dotnet run --project src/EraLoc.Host -- export-pending --db eraloc.db --game <game-dir> --out <work-dir> --tier L1_CoreSkeleton --clean`
2. Translate `"translation": ""` fields directly in each exported `.json` file (leave untranslated items as `""` to skip automatically).
3. Bulk import flat `{"ID":"zh"}` (auto-mapped via `_idmap.json`) or `{"text_hash":"zh"}` JSONs with `TranslationLinter` validation (automatically skipping `_manifest.json` and `_idmap.json`):
   - MCP: `eraloc_import` with `{"inPath": "<work-dir>"}`
   - CLI: `dotnet run --project src/EraLoc.Host -- import --db eraloc.db --in <work-dir>`
4. Run standalone lease-free DB lint anytime via `eraloc_lint` (or CLI `lint --db eraloc.db [--game <dir>]`), and re-run `export-pending --clean` to refresh `_manifest.json` with only remaining pending files.

---

## 3. Phase 3: Write-Back & Unified Tiered Verification

1. **Apply Write-Back**:
   - MCP: `eraloc_apply` with `{"gameDir": "<source-game>", "outDir": "<output-dir>", "dbPath": "eraloc.db"}`.
   - CLI: `dotnet run --project src/EraLoc.Host -- apply --game "<source-game>" --out "<output-dir>" --db eraloc.db`
   - Core identifier CSVs (`Abl`, `Talent`, `Item`, `Chara*`, etc.) are written in the target language using zero-`.als` numeric-lowered linkage (`SymbolLinkageRewriter`), lowering ERB/Chara symbolic subscripts and `GETNUM(...)` calls to numeric indices while syncing `*NAME`/`CSTR` logic comparisons. Returns structured `SkippedItems` (with `Reason` and `Hint`) if any occurrence could not be patched.
2. **Unified Tiered Testing (`eraloc_test` / `eraloc test`)**:
   - Prefer `eraloc_test` as the single entry point for routine verification:
     - MCP: `eraloc_test` with `{"gameDir": "<output-dir>", "baselineDir": "<source-game>", "dbPath": "eraloc.db", "profile": "standard"}`
     - CLI: `dotnet run --project src/EraLoc.Host -- test --game "<output-dir>" --baseline "<source-game>" --db eraloc.db --profile standard`
   - Profiles:
     - `fast`: DB lint + incremental static baseline diff + title runtime smoke test.
     - `standard` (default): `+` DB-targeted translated function probing, `HTML_PRINT` validation, auto-explore button steps, residual Japanese check, and translated-line coverage cross-check.
     - `full`: `+` full-project static baseline verification and unextracted Japanese ERB scan.
   - For custom test cases (`varOverrides`, `forcedRand`) or testing `overlay.json`, use `eraloc_run_batch` (`run-batch`); `eraloc_scan_unextracted` remains available for targeted unextracted Japanese scanning.
3. **Overlay Pack Export (Optional)**:
   - MCP: `eraloc_export` (`outPath: "overlay.json"`).

---

## 4. Development & PR Guidelines (AST-First + Real-Game Regression Gate)

When modifying `EraLoc.Emuera` or adding new ERB/CSV analysis or write-back rules:
1. **Use `AstWalker` (`src/EraLoc.Emuera/AstWalker.cs`), never ad-hoc regex line scanning**:
   - Traverse instructions and expressions via `AstWalker.WalkInstructionExpressions`, `AstWalker.WalkExpression`, and `AstWalker.EnumerateArgumentExpressions` (which cover all `Emuera.Core` `Argument` subclasses).
   - Resolve `{ ... }` multi-line continuation blocks via `AstWalker.ResolveBraceContinuationRange` since `Emuera.Core` assigns `Position.LineNo` to the closing `}` line.
2. **Mandatory Verification Before Opening/Updating a PR**:
   - Run `dotnet test EraLoc.sln --configuration Release` and verify 0 failures.
   - For analyzer, extractor, or write-back changes, run a real-game regression check (e.g., `eraFGOK`) with `eraloc apply` and `eraloc test --profile standard`, confirming no spike in false-positive warnings and `newL2 == 0` against the unpatched baseline.
