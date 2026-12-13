# AGENTS.md — EraTrans v2 Localization Workflow

This repository provides **EraTrans v2** (`eratrans`), an AI-Agent-native localization engine for ERA (Emuera) games built on `.NET 10 + SQLite + Emuera.Core AST`.

When acting as a localization agent via the `eratrans` MCP server (configured in `.mcp.json`) or CLI, follow the unified workflow below.

---

## 1. Setup & Initialization

1. Build or verify the project once if needed:
   ```bash
   dotnet test EraTrans.v2.sln --configuration Release
   ```
2. Initialize (or refresh) the SQLite localization database from the target game directory:
   - MCP: `eratrans_init` with `{"gameDir": "<path-to-game>", "dbPath": "eratrans.db"}`
   - CLI: `dotnet run --project src/EraTrans.Host -- init --game "<path-to-game>" --db eratrans.db`
3. Inspect progress and existing glossary terms:
   - `eratrans_stats` (`dbPath`)
   - `eratrans_progress_by_file` (`dbPath`, optional `tier` / `groupDepth` / `onlyPending`) to plan `filePrefix` sharding
   - `eratrans_glossary_list` (`dbPath`, `onlyTranslated: true`)

---

## 2. Standard 3-Phase Translation Protocol (Pruned-IR + Server-Side Batch Lease)

### Phase 1: Translate CSV Glossary Terms First
CSV tables (`Abl.csv`, `Talent.csv`, `Train.csv`, `Item.csv`, `Flag.csv`, `Chara*.csv`, etc.) define core game terminology. Translating them first locks terminology before ERB dialogue/UI translation begins.

1. Lease the next chunk (CSV terms are prioritized automatically before ERB in each tier):
   - MCP: `eratrans_next_ir` with `{"tier": "L1_CoreSkeleton", "maxEntries": 80}` (returns `BatchId` and `IrPrompt`; no external `idMap` needed)
   - CLI: `dotnet run --project src/EraTrans.Host -- next-ir --db eratrans.db --tier L1_CoreSkeleton`
2. Translate concisely and consistently (keep UI/stat labels short and natural).
3. Commit via `eratrans_commit_ir` with `{"batchId": "<BatchId>", "translations": {"2A": "..."}}` (or CLI `commit-ir --db eratrans.db --batch <BatchId> --in tr.json`). Committed CSV terms automatically sync into the `glossary` table and appear in `[GLOSSARY]` hints in subsequent ERB chunks.
4. Optionally pin or adjust critical terms via `eratrans_glossary_upsert`.

### Phase 2: Translate ERB Scripts by Tier (`L1` -> `L2` -> `L3`)
Work through tiers in priority order:
1. `L1_CoreSkeleton` — Titles, main menus, system UI, core gameplay loops.
2. `L2_ReachableGameplay` — Reachable commands, shops, training, events.
3. `L3_BulkContentAndKojo` — Character dialogue (`KOJO`) and bulk flavor text.

For each chunk:
1. Call `eratrans_next_ir` with `{"tier": "<Tier>", "maxChars": 12000, "maxEntries": 80}` (optionally pass `filePrefix` such as `"ERB/KOJO/"` to shard work across parallel subagents without overlap).
2. Translate every `[2A]` / `[B9]` short-ID item into natural target-language prose while honoring `[GLOSSARY]` hints and branch context (`IF`/`CASE`).
3. Commit via `eratrans_commit_ir` with `batchId` and `translations` (which runs the unified `TranslationLinter.ValidateCommit` gate).
4. If any item is rejected, inspect the returned `LinterRejections` and `StoreRejectionDetails` (`Id`, `Original`, `Reason`, `RelFile`, `FuncName`, `LineNo`, `Hint`), fix the rejected IDs, and re-commit with the same `batchId` (already-accepted items are skipped automatically).
5. If a subagent aborts mid-batch (or after `allowPartial: true`), use `eratrans_list_batches` to inspect active leases and call `eratrans_release_batch` (`batchId`) to release the lease immediately for other agents.
6. To inspect surrounding translated/pending lines in a file or function (e.g. `Chara*.csv` or `KOJO`), use `eratrans_inspect_context` (`relFile` or `funcName`, optional `aroundLine`).
7. To fix or re-queue committed entries, use `eratrans_query_texts`, `eratrans_update_text`, and `eratrans_reset_texts` (`Verified` entries are protected unless `includeVerified: true`).

### Strict Rules (Never Violate)
- **Preserve all placeholders verbatim**: `%...%` (e.g. `%CALLNAME:TARGET%`, `%TOSTR(LOCAL)%`), `{...}` (e.g. `{LOCAL}`, `{0}`), and `\@...\@` inline conditionals. Never translate variable names, alter delimiter counts, or invent new placeholders.
- **Keep formatting & HTML structure intact**: Preserve line structure, ERA escape sequences (`\%`), and `HTML_PRINT` tags/locked attributes.
- **Respect `[GLOSSARY]` hints**: Match established CSV terminology for abilities, talents, items, and character names.

---

## 3. Phase 3: Lint, Write-Back & Baseline Verification

1. **Static Lint**:
   - MCP: `eratrans_lint` (`dbPath`)
   - CLI: `dotnet run --project src/EraTrans.Host -- lint --db eratrans.db`
   - Fix any `PRINTC_OVERFLOW` or formatting warnings before export.
2. **Apply Write-Back & Verify**:
   - MCP: `eratrans_apply` with `{"gameDir": "<source-game>", "outDir": "<output-dir>", "dbPath": "eratrans.db", "verify": true}`
   - CLI: `dotnet run --project src/EraTrans.Host -- apply --game "<source-game>" --out "<output-dir>" --db eratrans.db --verify`
   - `apply --verify` automatically runs baseline diffing against `<source-game>` and returns `newLevel2`, `newLevel3`, `newDiagnostics`, plus structured `SkippedItems` (with `Reason` and `Hint`) if any occurrence could not be patched.
   - You can also re-run standalone baseline diff verification anytime:
     CLI: `dotnet run --project src/EraTrans.Host -- verify --game "<output-dir>" --baseline "<source-game>"`
   - Run a zero-config runtime smoke test after write-back via `eratrans_run_batch` (`{"gameDir": "<output-dir>", "smoke": true}` or omitting `cases`).
3. **Overlay Pack Export (Optional)**:
   - MCP: `eratrans_export` (`outPath: "overlay.json"`).
