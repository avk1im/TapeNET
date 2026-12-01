# TapeNET Solution — Context Primer

## Solution Structure

The **TapeNET** solution (`\TapeNET`) targets **.NET 8 / C# 12** and includes the following projects:

| Project | Type | Role |
|---------|------|------|
| `TapeLibNET` | Class library | Core tape I/O library — drives, agents, TOC, streams, serialization |
| `FclNET` | Class library | FCL (File Conditions Language) — DSL for file filtering by name, path, size, date, attributes |
| `AiNET` | Class library | AI provider discovery and chat completion support via `Microsoft.Extensions.AI` |
| `FclAiNET` | Class library | AI-assisted natural language → FCL translation using `AiAI` |
| `HelpNET` | Class library | Interactive AI-supported help system. Used for `TapeWinNET` |
| `TapeConNET` | Console app | CLI tape backup utility (`tapecon`) — verb-based command-line interface (System.CommandLine + Spectre.Console) |
| `TapeWinNET` | WPF app | GUI tape backup manager — MVVM, tree-based navigation, log pane, FCL-based file filtering |
| `TapeServiceNET` | ASP.NET Core service | Windows Service / console host exposing `TapeDriveGrpcService` over gRPC (port 50551) |
| `FclAiNET.Test` | Console app | Interactive NL → FCL REPL for testing AI translation |

**Test projects:** `FclNET.Tests` (xUnit, 469+ tests covering lexer, parser, validator, evaluator, formatter, pipeline). `TapeLibNET.Tests` (xUnit, ~5,000 tests covering virtual drives, navigation, streams, TOC serialization, backup/restore agents, incremental chains, multi-volume, error handling, service-layer round-trips, and gRPC remote-backend round-trips via `LocalHostBackendTests` / `RemoteHostBackendTests`). `TapeConNET.Tests` (xUnit, 56+ tests covering CLI parsing, lifecycle, FCL filtering, backup/restore round-trips, large/incremental stress scenarios, and the embedded-docs verb).

**Dependencies:** The apps depend on the libraries. `TapeLibNET` remains independent of the other projects. `TapeServiceNET` depends on `TapeLibNET` only; proto-generated stubs are compiled in `TapeLibNET` (`GrpcServices="Both"`) and consumed via project reference. `FclNET` has no dependencies on other solution projects. `FclAiNET` depends on `FclNET`, `AiNET`. `TapeWinNET` depends on `FclNET` for file filtering in the MainWindow via the `FclTapeFileFilter` adapter (the restore pipeline uses a dictionary-based selection path — see below) and on `HelpNET` for interactive help. `TapeConNET` depends on `FclNET` for its `ITapeFileFilter`-based restore path. 

Git repo: `https://github.com/avk1im/TapeNET`, branch `master`.

---

## FclNET — FCL Language Library

### Overview

FCL (File Conditions Language) is a small domain-specific language for expressing file filtering criteria. It supports matching on file names, paths, sizes, dates, and attributes using comparison operators and logical connectives (`and`, `or`, `not`, parentheses). FCL is case-insensitive for keywords; the formatter emits a canonical form.

Full language specification: `FclNET/FCL-Specification.md`.

### Processing pipeline

```
Input string → FclLexer → Token stream → FclParser → AST
                                                       ↓
                                                  FclValidator → List<FclDiagnostic>
                                                       ↓
                                                  FclEvaluator → bool (per file)
                                                       ↓
                                                  FclFormatter → normalized FCL string
```

`FclPipeline` wraps all stages behind concise entry points: `TryParse`, `Evaluate`, `Select`.

### Key types

| Type | Role |
|------|------|
| `FclLexer` | Tokenizes input, handles comments, quoted strings, size/date literals |
| `FclParser` | Recursive-descent parser producing an immutable AST; expands syntactic sugar (semicolon shortcuts, value chains) |
| `FclValidator` | Semantic validation — type mismatches, invalid regex, unknown attributes |
| `FclEvaluator` | Evaluates AST against `IFclFileInfo`; preprocesses wildcard patterns, caches regex |
| `FclFormatter` | AST → canonical FCL string; supports inline/multi-line modes, value chain collapsing, semicolon re-collapsing |
| `FclPipeline` | One-stop API: `TryParse`, `Evaluate`, `Select(expression, files)`, `Select(string, files)` |
| `FclParseResult` | Record with `Expression` (AST root) and `Diagnostics`; `IsValid` convenience property |

### AST hierarchy

```
FclExpression (abstract)
  FclChainExpression (abstract) — shared operand array + value-chain logic
    FclOrExpression             — two or more branches joined by "or"
    FclAndExpression            — two or more branches joined by "and"
  FclNotExpression              — negation of a sub-expression
  FclGroupExpression            — parenthesized sub-expression
  FclCondition                  — Field Operator Value leaf node
  FclErrorExpression            — sentinel for parse errors

FclValue (abstract)
  FclStringValue                — string literal (quoted/unquoted)
  FclSizeValue                  — parsed size with unit (e.g. 10MB → 10485760 bytes)
  FclAbsoluteDateValue          — concrete date/time
  FclRelativeDateValue          — anchor + offset, resolved at evaluation time
  FclAttributeValue             — attribute flag identifier
```

All nodes carry a `SourceSpan` for diagnostic positions. Formatting logic is encapsulated in each node's `FormatTo` method (polymorphic, not a static helper).

### IFclFileInfo interface

The evaluator operates against an `IFclFileInfo` abstraction, keeping FclNET independent of `TapeLibNET`:

```csharp
public interface IFclFileInfo
{
    string FullName { get; }
    long Size { get; }
    DateTime CreationTime { get; }
    DateTime LastWriteTime { get; }
    FileAttributes Attributes { get; }
}
```

### Language highlights

- **Fields:** `FullName`, `Name`, `Extension`, `Path`, `Size`, `Created`, `Modified`, `Attributes`
- **Operators:** type-specific — string (`equals`, `contains`, `matches`, `notMatches`, `regex`), date (`before`, `after`, `beforeOrOn`, `afterOrOn`), size (`greaterThan`, `lessThan`, etc.), attribute (`have`, `notHave`). Symbolic aliases (`==`, `!=`, `<`, `>`, `<=`, `>=`) accepted.
- **Values:** unquoted/quoted strings, size literals with units (`10MB`, `1.5GB`), absolute dates (ISO 8601 or locale), relative dates (`today-7d`, `now-2h`), attribute flags (`Hidden`, `ReadOnly`, `System`, `Archive`, `Temporary`).
- **Syntactic sugar:** Semicolon shortcuts for multi-pattern matching (`Name matches "*.doc; *.txt"`), value chains (`Extension equals doc or docx or txt`), comment lines (`//`).
- **Diagnostics:** Unified `FclDiagnostic` structure with severity, error code, message, and source span — used for parse, validation, and runtime errors.

---

## FclAiNET — AI-Assisted FCL Generation

### Overview

FclAiNET translates natural language file filter descriptions (e.g. "large photos from last week") into validated FCL expressions using LLM chat completions. Built on `Microsoft.Extensions.AI` (`IChatClient`), it supports both local (Ollama, LM Studio) and cloud (GitHub Models, OpenAI, Azure OpenAI) providers.

### Key types

| Type | Role |
|------|------|
| `FclAiTranslator` | Core translator: NL → chat completion → FCL → `FclPipeline.TryParse` validation → canonical output |
| `FclAiProviderFactory` | Provider discovery and creation: probes local endpoints, checks env vars, falls back to user interaction |
| `FclAiSystemPrompt` | System prompt with condensed FCL language reference (~2 KB); two variants (direct mode / tool mode) |
| `FclAiTools` | `AIFunction` tool definitions (`ValidateFcl`, `FormatFcl`) for LLM self-validation via function calling |
| `IFclAiInteraction` | UI callback interface for provider status and cloud credential prompting (like `ITapeFileNotifiable`) |
| `FclTranslationResult` | Result record: `Success`, `Fcl` (canonical), `Expression` (AST), `Explanation` (on failure), `Attempts` |
| `FclAiProviderChoice` | Provider selection record: `Provider`, `ApiKey`, `ModelId`, `Endpoint` |

### Translation modes

Detected automatically on the first request:

- **Tool mode** — the LLM invokes `ValidateFcl`/`FormatFcl` tools via `FunctionInvokingChatClient` to self-validate within a single chat turn.
- **Direct mode** — fallback when tool calling is unsupported (HTTP 400) or the model emits fake tool-call JSON. The translator parses output externally and re-prompts with error context.

Both modes share an outer retry loop (default 3 attempts) with error feedback for iterative correction.

### Provider discovery order

1. Probe Ollama at `localhost:11434` (enumerate models via `/api/tags`)
2. Probe LM Studio at `localhost:1234` (enumerate models via `/v1/models`)
3. Check environment variables: `GITHUB_TOKEN`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`
4. Ask user via `IFclAiInteraction.ChooseCloudProviderAsync`

Local providers support model fallback: if the smoke test fails with one model, `TryNextLocalModel()` iterates through remaining models.

### FclAiNET.Test — Interactive Test App

A console REPL that exercises the full pipeline: provider discovery → smoke test (with model fallback) → interactive NL → FCL loop. Implements `IFclAiInteraction` as `ConsoleAiInteraction` for terminal-based provider selection and credential input.

---

## TapeLibNET — Library Architecture

### Core class hierarchy

```
TapeDrive                         — Win32 / virtual tape drive wrapper
TapeStreamManager                 — manages read/write streams, owns TapeNavigator
  TapeNavigator                   — tape positioning (partitions, filemarks, blocks)
TapeTOC                           — table of contents: media description, backup sets
  TapeSetTOC                      — per-set file list, block size, hash algorithm, flags
    TapeFileInfo                  — file descriptor + block position + hash

TapeTOC file selection (side-effect-free, dictionary-based):
  SelectFilesFromSets(incremental, checkedFilesBySet) — multi-set selection
  SelectFilesForOneSet(setIndex, incremental, selectedFiles) — single-set with chain traversal
  PickFilesByName(setFiles, selectedFiles) — name-based matching into a set
  CombineSelectedFiles(perSetLists) — merges per-set results into a flat list

TapeAgentBase (base)              — TOC backup/restore, header I/O, set verification, Notify* wrappers
  TapeSetAgent                    — set deletion (verified)
  TapeFileBackupAgent             — backup with multi-volume support (TapeBackupContext)
  TapeFileRestoreBaseAgent        — restore/validate/verify base
    TapeFileRestoreAgent          — writes files to disk
      TapeFileRestoreAgentEx      — adds target dir, subdirectory recursion, handle-existing
    TapeFileValidateAgent         — CRC-only validation (no disk writes)
    TapeFileVerifyAgent           — byte-by-byte comparison against disk files
```

### ITapeFileNotifiable + TapeFileStatistics

The library owns all file-operation statistics via a `TapeFileStatistics` struct (fields: `FilesTotal`, `FilesProcessed`, `FilesSucceeded`, `FilesFailed`, `FilesSkipped`, `BytesProcessed`). The struct is maintained by the agent's `Notify*` methods and passed `in` to every `ITapeFileNotifiable` callback:

```csharp
public interface ITapeFileNotifiable
{
    void BatchStart(int setIndex, in TapeFileStatistics stats);
    void BatchEnd(int setIndex, in TapeFileStatistics stats);
    bool PreProcessFile(ref TapeFileDescriptor fileDescr, in TapeFileStatistics stats);
    bool PostProcessFile(ref TapeFileDescriptor fileDescr, in TapeFileStatistics stats);
    FileFailedAction OnFileFailed(TapeFileDescriptor fileDescr, Exception ex, in TapeFileStatistics stats);
    void OnFileSkipped(TapeFileDescriptor fileDescr, in TapeFileStatistics stats);
}
```

Callers never track their own counters — they just read the snapshot. `StatsUndoFailure()` handles retry and end-of-media edge cases. Stats are reset at each public entry point (`BackupFileListToCurrentSet`, `RestoreFilesFromSets`, etc.).

### Multi-volume workflow

- **Backup**: `BackupFileListToCurrentSet` → `BackupFilesToCurrentSet` (loop) → on end-of-media: saves `TapeBackupContext`, returns `false` with `CanResumeToNextVolume == true` → caller ejects/inserts media → `ResumeBackupToNextVolume`.
- **Restore**: `RestoreFilesFromCurrentSetDownInt` iterates sets oldest-to-newest → if a set is on another volume: saves `TapeRestoreContext`, returns `false` with `CanResumeFromAnotherVolume == true` → caller ejects/inserts media → `ResumeRestoreFromAnotherVolume`.

A backup spans cartridges by writing continuation parts of the same logical set (shared `SetId` and `FileId` sequence);
the last volume's TOC describes the whole series. Restore starts from it and asks for earlier volumes as needed.
A cartridge that cannot be used is rejected rather than re-offered; the user may insert it again, skip the volume (restore only) or end.
See `Design-MultiVolume.md`.

### Virtual drive support

`VirtualTapeDriveBackend` provides file-backed virtual tape drives for testing without hardware. Created via `VirtualTapeDriveBackend.CreateFileBacked(...)` with configurable capabilities (`WithPartitions` / `WithSetmarks`), capacity, and IO speed simulation.

### Shared-block file packing (`TapeFilePacker`)

Complete design specification: `docs/Design-TapeFilePacker.md`.

Multiple files can share a single tape block, eliminating per-file alignment waste. Key design points:

- **`TapeAddress(long Block, uint Offset)`** replaces the old bare `long Block` everywhere a file's tape position is recorded (TOC, agents, services, apps). `ToString()` collapses to the bare block number when `Offset == 0`, so Phase 1 logs look identical to before.
- **`FmksMode` removed** — the per-file filemark mode was unsupported on LTO, slower, and no longer worth its plumbing cost. One filemark is still written after each TOC copy; no filemarks are written after content files.
- **Layered write pipeline** — `WorkerThreadTapeWriteBackend` (`ITapeWriteBackend`) serializes writes to `TapeDrive.WriteDirect` on a dedicated worker thread (double-buffered: one fill buffer + one in-flight buffer). `TapeFileWritePacker` owns the file registry, `CommitToken` machinery, buffer-swap logic, commit promotion, and rollback state. `TapeWriteStreamFacade` is the per-file `Stream` façade returned from `BeginFile()`.
- **Commit decoupling** — writing a file (`BeginFile` / stream `Write` / `EndFile`) is decoupled from committing it to tape. The `FilesCommitted` event fires (synchronously on the calling thread) when a file's tail block is durably on tape. `TapeFileInfo.Address` is stamped at commit time, not at `BeginFile` time.
- **`CommitToken`** — opaque correlation handle returned by `EndFile` (also accessible via `TapeWriteStreamFacade.CommitToken`). The agent keeps a `Dictionary<CommitToken, TapeFileInfo>` to match pending entries to their `FilesCommitted` payload. `PackedCommitTracker` encapsulates this dictionary, the TOC-append site, and the deferred `PostProcess` queue behind three verbs: `Register`, `OnCommitted`, `DrainPostProcess`.
- **Rollback state machine** — `DiscardOpenFile()` (in-memory truncation, no tape I/O in the common case) discards the currently-open file on source-read error; `RollbackPending()` discards all pending-commit files and repositions the drive to the last committed block on EOM. `TapePackerEndOfMediaException` carries the rolled-back token list across the packer/agent seam.
- **Layered read pipeline** — `WorkerThreadTapeReadBackend` (`ITapeReadBackend`) issues `Drive.ReadDirect` calls on a dedicated worker thread (one block at a time via `ReadOneBlock(byte[] buffer, int offset)`). `TapeFilePipelinedReader` owns a ring buffer of `slotCount × BlockSize` bytes (default 16 slots, rented from `ArrayPool<byte>.Shared`) and a worker thread that prefetches greedily forward from the current tape position, filling slots while the agent consumes already-delivered blocks. `BeginRead(TapeAddress, long)` arms the worker with a per-file `[startBlock, endBlockExcl)` window — the upper bound prevents the prefetcher from consuming the content-setmark that follows the file. Seek-and-resume (in-window address) avoids tape I/O entirely; seek-and-restart (backward / non-monotonic address) flushes the ring and redirects the worker. `TapeReadStreamFacade` is the per-file `Stream` façade, unchanged. The pipelined reader is disposed and recreated on every set boundary.
- **`TapeStreamManager` integration** — owns packer/backend lifecycle: `EnsurePackerCreated()` / `EnsureReadPackerCreated()` construct the respective stacks; `FlushAndDisposePacker()` / `DisposeReadPacker()` tear them down. `BeginPackedFile()` / `EndPackedFile()` and `BeginPackedFileRead()` / `EndPackedFileRead()` are the agent-facing entry points. `Manager.FilesCommitted` re-exposes the inner packer's event. The read-packer field is typed `ITapeFileReader?` so the pipelined reader and any future implementation are interchangeable without touching call sites.
- **Agent integration** — `TapeFileBackupAgent` packed methods sit alongside the legacy aligned methods (retained with `[Obsolete]` for TOC I/O and side-by-side testing). `TapeFileRestoreBaseAgent` restore agents (`TapeFileRestoreAgent`, `TapeFileValidateAgent`, `TapeFileVerifyAgent`) operate unchanged against the generic `Stream` returned by `BeginPackedFileRead` — the pipelined prefetch is fully transparent. The legacy `[Obsolete]` aligned restore methods (`RestoreNextFileAligned`, etc.) are retained in source for TOC-path testing; `TapeFileReadPacker` and `SyncTapeReadBackend` have been removed from the active build and preserved under `TapeLibNET/Excluded Files/`. Cross-path compatibility: legacy (aligned) backup output restores correctly through the packed path; packed backup output requires the packed restore path.

### Remaining capacity & early warning

Complete design specification: `docs/Design-RemainingAndEw.md`.

A tape drive's own "space remaining" figure cannot carry a backup's stop decision. It mis-reports at
beginning of media in **both** directions — an LTO-3 under-reports its capacity by 3.8%, an AIT-2
over-reports by 2.2%, an LTO-6 over-reports by 0.19% — and near the end of tape it either collapses to zero
while hundreds of megabytes remain writable (LTO-3, AIT, DAT) or keeps claiming phantom free space that
does not exist (DLT-V4). TapeLibNET therefore treats capacity as a small family of distinct quantities
rather than one number: the raw **reported** figure from the driver, the **estimated** figure obtained by
translating it through a per-drive+media calibration, and the **writable** figure the user actually spends
(estimated, less the table-of-contents reserve when the TOC shares the content partition). Two independent
over-report axes are measured, persisted and emulated: capacity mis-reported at beginning of media
(ReportedCapacityAtBom — which may be negative) and phantom free space still claimed at hard EOM
(PhantomFreeAtEom — in practice small, 0–2.4 GB). The large number is a third quantity entirely: the
**EW→EOM runway**, the bytes still writable after the drive's physical early warning fires — 32 GB on
LTO-4 and 110 GB on LTO-6, but under 500 MB on every pre-LTO drive measured.

TapeCalibrator measures a profile destructively once per drive+media; profiles persist in a shared store
and **auto-apply on drive open and media load**, so a measured profile is never left un-armed. Runs are
**resumable and recalibratable**: the run lays down a self-describing on-tape trail (header plus CRC-framed
body checkpoints), so a multi-hour run interrupted by a transport fault continues from its last checkpoint,
and a complete cartridge is re-measured cheaply after a firmware update or drive swap — yielding a
verdict-free delta that the service judges against policy thresholds. `InspectMedia()` reads that trail
non-destructively, so the UI can offer New / Resume / Recalibrate knowingly, and a Calibration Profiles
browser (Media ▸ Calibration Profiles…) reviews, applies and removes stored profiles outside the
destructive Calibrate flow.

TapeDrive.EarlyWarning turns all of this into the one signal that matters — "stop content now, there is
exactly room for the TOC" — piecewise: before the physical landmark it translates the reported figure
through the calibrated curve; after it, it **trusts the byte-count** down the measured runway and ignores
reported entirely. That tail rule is what protects LTO-3's 437 MB of writable tape, which its collapsed
report would otherwise abandon. One exception keeps it safe: a landmark first sensed on the first write after a
mount or seek (an append to a cartridge whose EOD is already past EW) may have been crossed earlier, so its
byte-count is capped by the curve sampled at that moment (`docs/Design-Pew.md` §7.3). The engine lives in
`EarlyWarningTracker` (sequencing, reserve, clamp), `EarlyWarningStrategy`/`CurveStrategy` (the arithmetic and
the mechanism selection) and `EwLandmark` (where EW — and, reserved, programmable EW — first fired); `TapeDrive`
delegates to it.

**What it brings:** a trustworthy figure instead of a guess, and a cartridge filled to its real end —
without calibration a backup must stop at the drive's physical early warning and abandon the entire unknown
tail; with calibration it deliberately writes *past* that landmark, byte-counting down the measured
distance, and stops with precisely the TOC reserve left.

**Across generations:** validated against eight cartridges over six drives in three behavioral classes
(AIT-2, DAT-320, DLT-V4, LTO-3/4/6). Where no measurement exists, the a-priori model is differentiated by
drive generation into three safety envelopes — LTO-4+ gets a 1% margin and a real 3% runway; LTO-1..3 and
pre-LTO get a 2% margin with a 1 MB emergency backstop — deliberately wasting 1–2% of tape on collapse
drives rather than risking an overrun, and reclaiming it as soon as a measured profile exists. The
mechanism is labeled honestly: on generations 0–3 the physical EW fires far too late to be the real
mechanism (the a-priori curve pre-empts it), so *Estimation by* reads **Uncalibrated** rather than
overstating **Hardware**.

The UI is writable-first throughout: property panes pair reported / estimated on one row with Writable and
an *Estimation by* row beneath, the status bar reads `Writable X of Y`, the calibration result window leads
with the measured anchors and plots the reported→actual curve with the EW and EOM landmarks marked, and
virtual drives can emulate either over-report axis (and replay a measured profile) so the whole chain is
exercisable without hardware.

#### Media header — one-block cartridge identity

Complete design specification: `docs/Design-TapeHeader.md`.

Single-partition ("TOC-in-set") media stores the table of contents at end-of-data, so loading a cartridge
once meant a minutes-long seek to EOD merely to discover whether a TOC existed at all — and on a
calibration cartridge, a foreign tape or a blank one, that seek is pure churn that finds nothing. Every
medium TapeLibNET formats, or writes from beginning-of-media, now carries a **media header**: one 16 KiB
framed, CRC-guarded record at the beginning of the content partition that identifies the cartridge in a
single block read. It carries the TOC's MediaId (the series identity), the Volume number, a
self-describing TocPlacement (InSet / InPartition), the TOC's on-tape block size and a snapshot of the
media name — so a cartridge answers "whose am I, which volume, what kind?" without parsing a TOC, on
partitioned and single-partition media alike. **Division of labour:** the *agent* writes the header (pure
mechanism, at the two beginning-of-media moments — format, and the first set of every fresh volume), the
*service* evaluates it (identity policy and every user prompt), and the *navigator* counts and caches its
presence but never parses it. The header is additive and non-destructive: never inserted into
already-written media, and it never alters setmark or filemark counting.

**One grammar, one block, mutual recognition.** All header kinds share the `TapeHeader` record base and
`TapeFramer` framing, and both the media header and the calibration run header occupy the same standard
block via `TapeHeaderBlock` — the single point that owns the block size, the size guard and the
set-and-restore block-size discipline. One polymorphic read (`TapeFramer.TryUnpackHeader`) therefore
classifies any cartridge as backup media, a calibration cartridge, or unidentified, which is what lets
TapeCalibrator and the backup agent name each other's media ("this cartridge holds a backup" / "this is a
calibration cartridge") instead of failing blankly. Each kind is built by the subsystem that owns its
identity — TapeTOC for the media header, TapeCalibrator for the run header — sharing the grammar, not a
construction path.

#### Scan Media — TOC-less media survey

`TapeScanner` (`TapeLibNET/Scan`) walks a cartridge from BOM to EOD with **no TOC assumed** and returns a
`MediaScanMap` of fragments (media header, set headers, TOC copies, calibration header, unknown data),
serializable as `.tapescan` JSON. The layout is predicted from drive capabilities (`TapeMediaLayout.Predict`);
blocks are identified positively, marks are detected by the ordinary read, and the scan writes nothing.
By default it harvests TOC copies. `TapeServiceBase.ScanMediaAsync` / `RecoverTocAsync` wrap it: recovery
from the map needs no tape I/O, recovery from tape is guarded against a cartridge swap, and adoption goes
through the import path as `TOCSource.Recovered` (read-only, like a TOC from a file). Surfaces: WPF
**Media ▸ Scan Media…** (setup dialog, progress overlay, result window) and CLI `tapecon scan-media` /
`recover-toc`. Design: `docs/Design-ScanMedia.md`.

**Service verdicts and prompts.** The service reads one header per media load and judges it per operation,
producing a typed `TapeMediaVerdict` (Match, Unidentified, WrongKind, MediaIdMismatch, WrongVolume,
MediaInconsistent) presented through a single context-typed host callback with Retry / Proceed /
ProceedAlways / Abort — the host owning all localized wording, the library passing only verdict + context.
The golden rule is that **Unidentified never blocks**: blank, legacy and foreign media cannot be
*verified*, so legacy cartridges stay first-class citizens and only the positive mismatches prompt. Each
verb carries an opt-out for unattended use (ForceVolumeOverwrite, SkipVolumeCheck, SkipMediaHeaderCheck),
which silences prompts but never the header read.

**What it brings:** loading a calibration cartridge is reported instantly instead of churning to
end-of-data for a TOC that cannot exist, and genuinely unidentified media asks before the costly search;
overwrite, multi-volume continuation, restore, TOC import and calibration all verify identity before
destructive work (an overwrite mints a fresh MediaId, so surviving volumes of the overwritten series can
never be confused with the new one); and mixed series — a legacy volume 1 followed by headed continuation
volumes — restore correctly, because header presence is re-resolved per volume rather than assumed once.

**Applications:** TapeWinNET surfaces a Calibration Cartridge tree node carrying the header's details, plus
an optional modal *Inspect Media* probe that enriches it with the checkpoint trail (resumable / complete /
progress); the Open Virtual Drive dialog now recognizes a calibration `.vt` as *existing* media,
auto-selects "Open existing", and warns specifically that calibration data would be erased if the user
overrides to "Create new". TapeConNET renders the same report from `list` and `info` via a tolerant
IdentifyMedia lifecycle step, while backup / restore / validate / verify keep the strict TOC requirement.

**Trailing filemark:** the media header is followed by one filemark, so beginning-of-content is a post-mark write position on every drive.

##### Backup set headers — verified set navigation and verified destructive writes

Complete design specifications: `docs/Design-SetHeader.md` and
`docs/Design-SetHeader-VerifiedWrite.md`.

Set positioning was *trusted*: the navigator counted marks and declared itself at set N,
and nothing checked that claim. Every backup set on headed media now carries a **set
header** — one 16 KiB framed, CRC-guarded block at the head of its data, holding the
set's identity (`MediaId`, `Volume`) and its two indices — so positioning is **checked**
before a single file byte is delivered, and where the fault is a recoverable miscount,
**self-corrected**. Presence is declared per volume by the media header
(`HasSetHeaders`), never probed, so legacy cartridges stay first-class citizens and a
mixed series (legacy volume 1, headed volumes 2+) restores correctly. The header is
additive and position-neutral: no tapemark, no change to setmark or filemark arithmetic,
and no extra tape movement on the restore path.

**Verified destructive navigation** extends the same record to the two paths that
*destroy* data. Overwriting a set and deleting a tail both read the set header standing
at the target and refuse unless it is the set the TOC describes (SH-13) — while the
performance-critical path pays nothing, since a set appended at end-of-data has no
predecessor record to read. When a cartridge's tail no longer matches its TOC — the
aftermath of a backup that died mid-set — a **two-stage recovery** runs on every agent
alike: believe the header over the arithmetic and move the delta; if that does not settle
and the count ran backward, re-navigate forward from begin-of-content and verify again.
A navigation that *fails outright* with a positional error is the same fault through a
different channel, and gets the same cure. Restores benefit as much as deletes.

**What it brings:** a restore that lands on the wrong set detects it and repairs itself
instead of failing a CRC check or silently delivering another set's bytes; a cartridge
swapped mid-operation is caught at set access rather than only at load; an overwrite or
delete that would have destroyed the wrong set is refused with the tape untouched; and a
cartridge whose tail is damaged can be brought back to a sound state — by deleting its
trailing sets, which is precisely the verb the recovery makes reachable.

**Surfacing:** set-level anomalies reach the user through
`ITapeFileNotifiable.OnSetAnomaly` / `OnSetAnomalyRecovered` and
`ITapeServiceHost.OnSetAnomalySelect`, accumulated into `TapeSetStatistics` (nested in
`TapeFileStatistics`, so every existing callback receives it) and rendered as a closing
summary with an actionable recommendation — repair the trailing sets, or check the drive
and the cartridge. A corrected drift is reported at Warning, never Trace: it means the
drive or the medium miscounted marks, and the summary is the only place that fact reaches
whoever is holding the cartridge. `DeleteBackupSetsExAsync` returns a
`DeleteSetsResult` that distinguishes *"refused, tape unchanged"* from *"failed
part-way"*.

**Applications:** both apps expose `VerifySetHeader` and `CorrectSetNavigation` in their
Advanced groups — worded as behaviour, not suppression, since disabling verification
disables a data-protection check rather than a prompt. WPF prompts through a
`MediaMismatchDialog` naming both sets; the CLI splits unattended by stakes (a read-path
recovery proceeds, a destructive one declines, both logged).

#### On-tape format V2.1

Complete design specification: docs/Design-FormatV21.md.

Every record TapeNET writes — TOC, per-file headers, media / set / calibration headers, calibration checkpoints and
virtual-media state — is **format V2.1**: a common `TpN#` magic at byte 0, a u16 record kind, a major / minor version
and a varuint body length, followed by tagged fields (`(number << 1) | critical`, length, value). Unknown fields are
skipped, unknown *critical* fields refuse the record, so a field can be added without a version bump. Framed records
carry their own CRC-64; the TOC stream carries one trailing CRC-64. Times are UTC on tape and in memory.

**Format core** (`TapeLibNET/Format/`): `TapeSchema<T>` declares each record as a table — one line per field, both
directions, no reflection; the property's type picks the codec. Records implement `ITapeRecord<T>` (body only);
`TapeRecordWriter` / `TapeRecordReader` own the prologue; `TapeFrame` (block or inline frame) and `TapeCrc64Envelope`
(TOC stream) own the CRC. Immutable domain types serialize through small mutable wire DTOs.

**Self-describing data.** Every 2.1 file starts with an inline file header frame (SetId, FileId, full path, length,
attributes, UTC times) followed by a one-byte codec prefix; the TOC lists files in self-contained batches of up to
4,096 entries with front-coded names. A file's identity is `SetId ‖ FileId`; FileIds are never reused. A header-less
set is still identifiable from its first file — Scan Media uses this with no TOC.

**Legacy, read forever.** The pre-2.1 `TF` records are read by the frozen, internal `TapeLibNET.Legacy` namespace and
never written by the product. A legacy tape's TOC upgrades to 2.1 on its first write (one log warning, no prompt);
legacy sets keep their 12-byte file headers and restore unchanged, and one tape or one multi-volume series may mix
both. The legacy writers live in the test project only; through the agents' `ITapeRecordEmitter` seam they let the
real agents write genuine legacy tapes for tests.

**Frozen both ways.** Legacy records and the Phase 0 legacy virtual images are pinned by goldens in
`TapeLibNET.Tests/Golden/Legacy/`; the 2.1 records by 11 cases in `Golden/V21/`, read forever and checked against the
writer byte for byte (`FormatGoldenV21Tests`). The 2.1 goldens are frozen at the 2.1 release; encryption adds its own
cases.

**Virtual media.** The `.vrt` metadata is a 2.1 record that stores only what cannot be derived and is cross-checked on
load. Metadata that cannot be read fails the load instead of silently recreating — and wiping — the medium.

### Win32 BackupRead / BackupWrite file I/O (`TapeBackupStream`)

Complete design specification: `docs/Design-BackupRead-BackupWrite.md`.

All file reads (backup) and writes (restore/verify) go through Win32 `BackupRead` /
`BackupWrite` rather than plain `FileStream`, capturing all NTFS streams of a file as
an opaque blob: main data, ACLs/security descriptors (`BACKUP_SECURITY_DATA`), Alternate
Data Streams (`BACKUP_ALTERNATE_DATA`), Extended Attributes, reparse points, and sparse
block maps.

Key design points:

- **Pure pass-through wrappers** — `TapeBackupSourceStream` (`BackupRead`) and
  `TapeBackupTargetStream` (`BackupWrite`) are `Stream`-derived wrappers that forward
  bytes directly; Win32 owns all `WIN32_STREAM_ID` framing via its internal `lpContext`
  pointer. No framing parsing or state machine is implemented in the wrappers.
- **`bProcessSecurity = false` consistently** — security processing is disabled on every
  call to the same context handle. Mixing `true`/`false` on the same handle corrupts
  internal Win32 state (causes hangs). SACLs are omitted; DACLs are preserved via
  `READ_CONTROL` / `WRITE_DAC`.
- **Reduced access rights** — `ACCESS_SYSTEM_SECURITY` and `WRITE_OWNER` are intentionally
  omitted so the wrappers operate without `SeSecurityPrivilege` / `SeRestorePrivilege`.
- **`SizeOnTape` on `TapeFileInfo`** — the exact on-tape blob byte count (header +
  `BackupRead` body) is persisted in the TOC. For the packed path it is sourced from
  `CommittedFile.Length` in `PackedCommitTracker.OnCommitted`; for the legacy aligned
  path it is set from `wstream.Length` after the buffered copy. The packed restore path
  uses `SizeOnTape` to size its per-file read window.
- **Both backup paths covered** — the packed (`BackupFile`) and legacy aligned
  (`BackupFileAligned`, `[Obsolete]`) paths both use `TapeBackupSourceStream`, so
  sets written by either path restore correctly through the packed restore path.
- **`PostProcessFileInternal` still runs** — timestamps and file attributes are applied
  after `TapeBackupTargetStream` is closed; these are complementary to `BackupWrite`
  (which restores stream content and security descriptors only).
- **Empty-file edge case** — `BackupRead` may return 0 bytes for a zero-byte file with no
  additional NTFS streams; this is a legitimate end-of-backup signal, not an error.

### Per-file software compression (ZSTD)

Complete design specification: `docs/Design-Compression.md`.

Software compression is a per-set option (`TapeCompression { None, Hardware, Software }`)
that sits alongside `HashAlgorithm` and `BlockSize` in `TapeSetTOC`. When `Software` is
selected, file bodies are compressed individually using ZSTD (via **ZstdNet**) as they flow
through the backup pipeline. Restore is fully transparent — the per-file codec flag
(`TapeFileCodec { Stored, Zstd }`) in `TapeFileInfo` tells the restore agent whether to
decompress, with no user action required.

Key design points:

- **Body-only, per-file** — file headers are always written raw; only the body is
  compressed. This preserves the packer's `TapeAddress(Block, Offset)` + `SizeOnTape`
  random-access model and keeps selective restore working unchanged.
- **Hash over uncompressed bytes** — `HashingStream` wraps the source *before* the
  compressor on backup, so `tfi.Hash` is codec-independent. On restore, decompression
  wraps `rstream` *before* the `HashingStream`, so the same hash validates all three
  compression modes without any algorithm changes.
- **`ProbingCompressionStream`** — avoids full-file buffering by compressing a 128 KiB
  probe window (one ZSTD block) first. If the probe compresses well the stream switches to
  a live ZSTD frame for the remainder; otherwise it falls back to storing the file
  uncompressed (`TapeFileCodec.Stored`). A session-scoped `Session` object (reusable
  `MemoryStream` buffers sized via `Compressor.GetCompressBound`) is reused across all
  files in a set to eliminate per-file heap allocation.
- **Hardware compression interlock** — `TapeDrive.SetHardwareCompression(bool)` is called
  at the start of each set's backup and restore to disable the drive's hardware compressor
  for `Software`/`None` sets and re-enable it for `Hardware` sets, preventing
  double-compression.
- **`CompressionPreset` helper** — translates between human-readable specifiers
  (`off`, `none`, `hardware`, `low`/`medium`/`high`, `1`–`19`) and the
  `(TapeCompression, level)` pair stored in the TOC. Shared by both the WPF app and the
  CLI to avoid duplication.
- **Multi-volume** — `TapeSetTOCParams` carries `Compression` + `CompressionLevel`;
  `CopyFrom` propagates both to continuation sets automatically.
- **Codec on tape** — 2.1 file bodies start with a one-byte codec prefix that must match the TOC's codec; legacy sets carry the codec in the TOC only (Design-FormatV21 §5.3).

### Remote backend (`TapeLibNET.Remote`)

`RemoteTapeDriveBackend` is a `TapeDriveBackend` subclass that forwards every operation to a remote `TapeDriveGrpcService` via gRPC, making a network-attached tape drive a transparent drop-in for `TapeDrive`. All backend properties are served from a cached `BackendState` snapshot piggybacked on every RPC response.

**Session management:** gRPC is stateless at the request level, so sessions are tracked via the `x-tape-session-id` metadata header. The server issues a session ID in the response headers of `OpenWin32` / `OpenVirtual`; the client stores it in `_sessionId` and attaches it to every subsequent call via `WithSession()` (`CallOptions` with the header). The server's `TapeDriveSessionRegistry` maps session IDs to backends, enabling multiple clients to work with separate drives concurrently.

| Type | Role |
|------|------|
| `RemoteHostSettings` | Record: `Host`, `Port` (default 50551), `UseTls`, `DangerousAcceptAnyServerCertificate`; `DisplayLabel` and `ChannelAddress` computed properties; `BuildChannelOptions()` constructs the `GrpcChannelOptions` (with `SocketsHttpHandler` for TLS) |
| `RemoteTapeDriveBackend` | `TapeDriveBackend` subclass; owns the gRPC channel (or borrows one), stores `_sessionId`, forwards all operations |
| `RemoteVirtualVolumeInfo` | Record in `TapeLibNET/Remote/`: `Name`, `VirtualMediaDescriptor Media`, `VirtualTapeDriveCapabilities Caps`, `uint BlockSize`, `long BytesWritten`, `DateTime CreatedUtc`, `bool IsCurrent` — mapped from the server catalog |
| `OpenVirtualRequest` | Proto message passed to `OpenVirtual` — carries backend type (memory / memory-map / file) and capabilities |

**Key implementation notes:**
- `Open(uint)` and `OpenVirtual(OpenVirtualRequest)` use the async client stubs to await `ResponseHeadersAsync` before awaiting the response, extracting the session ID from headers.
- `Close()` sends the session header on the close call (so the server can remove the session entry) then clears `_sessionId`.
- `_ownsChannel` controls whether `Dispose` shuts down the underlying `GrpcChannel` — borrowed channels (test fixtures) are left open.
- **Keepalive timer:** after a successful `Open` / `OpenVirtual`, a `System.Threading.Timer` fires every `PingInterval` (default 9 minutes) and sends a `Ping` RPC (`SendPing`). Failures are logged non-fatally and do not close the session. The timer is stopped (and disposed) in `Close()` and `Dispose()`. This prevents the server-side idle reaper from evicting sessions that are open but momentarily idle.
- **Sessionless helpers** — `ProbeDrives(maxDrive)`, `GetServerInfo()` require no `_sessionId` and can be called before any `Open*`. Used for host health-checks and remote drive-menu population.
- **Async Open/Close** — `OpenAsync`, `OpenVirtualAsync`, `CreateTempVirtualAsync`, `CloseAsync` are `Task`-returning counterparts to the sync methods. All use `.ConfigureAwait(false)` to avoid capturing the WPF dispatcher context. A `WithSession(CancellationToken)` private overload keeps session-header construction in one place.
- **`CreateTempVirtual` / `CreateTempVirtualAsync`** — `string? name = null` sentinel: `null` → in-memory drive; non-null → file-backed named temp drive on the server. Capacity is not reflected until after `ReloadMedia()`.
- **`ListSessionVolumes` / `ListSessionVolumesAsync`** — retrieves the server's named-volume catalog for the current session; returns `IReadOnlyList<RemoteVirtualVolumeInfo>`. Used by TapeWinNET's `OpenRemoteVirtualDriveWindow` to populate the volume picker.
- **`TapeServiceBase.Remote.cs`** — partial class in `TapeLibNET/Services/` that owns all remote session fields and lifecycle methods: `OpenRemoteDriveAsync`, `OpenRemoteVirtualFileAsync`, `CreateRemoteVirtualDriveAsync`, `InsertRemoteVirtualMediaAsync`, `InsertRemoteVirtualMedia` (sync, for use inside media-change callbacks that already hold `_operationLock`), `ListRemoteSessionVolumesAsync`, `FormatRpcError`. `IsRemoteDrive` property lets the WPF layer gate remote-only UI (IO speed controls, format path, media-insert prompts).

---

## TapeLibNET.Tests

xUnit test project with **~5,000 tests** across test classes covering the library core and service-layer round-trips, all running against memory-backed virtual tape drives (no hardware required). Parallel execution is disabled globally due to shared virtual drive state.

### Drive profiles

Tests are parameterized via `[Theory]` + `[MemberData]` across four `DriveProfile` configurations: `Setmarks`, `Partitions`, `SeqFilemarks`, `FilemarksOnly` — ensuring consistent behavior across all tape partitioning strategies.

### Test coverage areas

| Class | Scope |
|-------|-------|
| `VirtualDriveBasicTests` | Virtual drive creation, capabilities, basic I/O |
| `TapeNavigatorTests` | Tape positioning — partitions, filemarks, blocks |
| `TapeStreamManagerTests` | Stream lifecycle, read/write coordination |
| `TapeStreamBufferTests` | Low-level buffer packing/unpacking (pure unit tests) |
| `TapeTOCRoundTripTests` | TOC serialization/deserialization fidelity |
| `TapeBackupAgentTests` | Backup agent — single set, append, overwrite |
| `TapeRestoreAgentTests` | Restore/validate/verify agents |
| `BackupRestoreRoundTripTests` | End-to-end backup → restore with byte-level verification |
| `IncrementalBackupRestoreTests` | Multi-wave incremental chains with modified/added/deleted files |
| `MultiVolumeBackupRestoreTests` | End-of-media continuation across volumes |
| `FileEdgeCaseTests` | Empty files, long paths, special characters |
| `LargeFileTests` | Files exceeding single-block sizes |
| `StatisticsTests` | `TapeFileStatistics` / `ITapeFileNotifiable` callback correctness |
| `ErrorHandlingTests` | Skip/Retry/Abort failure policies via `OnFileFailed` |
| `PartitionsVsSetmarksComparisonTests` | Cross-profile behavioral equivalence |
| `ServiceBaselineTests` | `TapeServiceBase` single-volume round-trips, append sets, mid-run abort, CRC validate |
| `ServiceIncrementalTests` | Three-wave incremental chain, per-set restore selection |
| `ServiceMultiVolumeTests` | Volume-spanning backup and restore via `MultiVolumeTapeServiceHost` |
| `ServiceSelectiveRestoreTests` | Hand-picked `TapeFileInfo` subset restore across multiple sets |
| `LocalHostBackendTests` | Full gRPC round-trip: `RemoteTapeDriveBackend` → in-process `TapeDriveGrpcService` → `VirtualTapeDriveBackend`; always runs |
| `RemoteHostBackendTests` | Same suite against an external `TapeServiceNET` process; skips automatically when the service is unreachable. Excluded from routine runs by `TapeNET.runsettings` (`FullyQualifiedName!~RemoteHostBackendTests`); run explicitly with `dotnet test --filter "FullyQualifiedName~RemoteHostBackendTests"` or by deselecting the runsettings in VS Test Explorer |

### Key test helpers (`Helpers/`)

| Helper | Role |
|--------|------|
| `VirtualTapeFixture` | Factory for memory-backed virtual drives with pre-configured `DriveProfile`; creates agents, TOC, and convenience `BackupFiles` method |
| `MultiVolumeVirtualTapeFixture` | Extends `VirtualTapeFixture` for capacity-limited multi-volume scenarios |
| `TempFileTree` | Deterministic temp directory + file generation with configurable sizes and timestamps; auto-cleanup via `IDisposable` |
| `TempVirtualMedia` | Owns temp on-disk virtual-tape files (content + optional initiator) for service-layer round-trip tests; auto-cleanup via `IDisposable` |
| `TestTapeServiceHost` | `ITapeServiceHost` recorder — records every `Report` call, queues canned answers for `Confirm`/`Select`/`Ask`, exposes assertion helpers (`HasErrors`, `StateChanges`, etc.) |
| `MultiVolumeTapeServiceHost` | Extends `TestTapeServiceHost`; drives automatic volume-swap callbacks using pre-created `TempVirtualMedia` instances |
| `TestNotifiable` | `ITapeFileNotifiable` recorder — captures all callbacks with assertion helpers (`AssertAllSucceeded`, `AssertFileCount`, etc.) |
| `FileComparer` | Byte-for-byte comparison of original vs. restored files |
| `XunitLoggerFactory` | `ILoggerFactory` bridge routing library log output to xUnit's `ITestOutputHelper` |
| `LocalHostTapeServiceFixture` | xUnit collection fixture that hosts `TapeDriveGrpcService` in-process on a random port; shared across all `LocalHostBackendTests` |
| `RemoteHostTapeServiceFixture` | xUnit collection fixture that connects to an already-running `TapeServiceNET`; reads `remote-test-settings.json` (gitignored) or `TAPE_REMOTE_*` env vars; probes the channel on startup and sets `IsConfigured = false` (skip) if the service is unreachable |
| `RemoteVirtualTapeFixture` | Per-test fixture used by both remote test classes; instructs the server to open a memory-backed virtual drive via `OpenVirtual` and wraps the result in a local `TapeDrive` |

---

## TapeServiceNET — Remote Tape Service

ASP.NET Core gRPC service (`tapesvc.exe`) that exposes a `TapeDriveBackend` over the network on port 50551 (HTTP/2, no TLS by default). Runs as a Windows Service (`sc.exe create`) or as a console process for development. The binary name is `tapesvc`; assembly name is set via `<AssemblyName>tapesvc</AssemblyName>`.

**Proto stubs** are generated in `TapeLibNET` (`GrpcServices="Both"`) and consumed via project reference — no `.proto` compilation in `TapeServiceNET` itself.

### Session registry

gRPC is stateless at the request level, so concurrent client support is built on a session-ID header (`x-tape-session-id`). On `OpenWin32` / `OpenVirtual` the service creates a backend, registers it in the singleton `TapeDriveSessionRegistry`, and writes the session ID into the response headers via `WriteResponseHeadersAsync`. Every subsequent RPC reads the header and resolves the backend via `RequireSession(context)`, which throws `Unauthenticated` (missing header) or `NotFound` (unknown/closed session) as appropriate.

| Type | Role |
|------|------|
| `TapeDriveSessionRegistry` | Singleton `ConcurrentDictionary<string, TapeDriveSessionEntry>`; owns backend lifetimes; `Add` / `Get` (touches `LastActivity`) / `Remove` (disposes backend) / `Dispose` (disposes all on shutdown) |
| `TapeDriveSessionEntry` | Record: `Backend`, `CreatedAt`, `RemoteIp`, `LastActivity` — metadata for logging and future timeout/reaper support |
| `TapeDriveGrpcService` | Transient gRPC service; resolves the session backend on each call; Open* handlers are `async` to emit response headers before returning |
| `Program.cs` | Registers `TapeDriveSessionRegistry` as singleton; maps `TapeDriveGrpcService`; enables Windows Service hosting |

**Concurrency model:** Multiple clients can each hold an independent session against different drives simultaneously. Physical drives are mutually exclusive at the OS level (`CreateFile` fails for the second opener). Virtual drives have no OS-level exclusion — two sessions can open the same virtual backend parameters; it is the caller's responsibility to avoid this.

**Session lifecycle / reaper:** Idle sessions are reaped by `TapeSessionReaperService`, a `BackgroundService` registered in `Program.cs`. It wakes on `ReaperInterval` (default 5 minutes) and removes any session whose `LastActivity` exceeds `IdleTimeout` (default 30 minutes), *unless* `ActiveRpcCount > 0` — sessions with an in-flight RPC are never evicted. `ActiveRpcCount` is managed by `TapeDriveSessionScope`, a disposable RAII guard acquired at the start of every RPC handler. Timeouts are configurable via `appsettings.json` under the `"TapeSession"` section (`TapeSessionSettings`). The `Ping` RPC (client-initiated keepalive) resets `LastActivity` without performing any drive I/O.

**Security:** No authentication beyond the session token. Firewall-level access control is the recommended approach for restricting which hosts can reach port 50551.

### RPCs

All RPCs are defined in `TapeLibNET/Protos/TapeDrive.proto` and compiled into both client and server stubs. Sessionless RPCs (no `x-tape-session-id` required) are safe to call before any `Open*`:

| RPC | Session? | Purpose |
|-----|----------|---------|
| `OpenWin32` / `OpenVirtual` / `CreateTempVirtual` | creates | Open a physical drive, file-backed virtual drive, or temporary in-memory / file-backed virtual drive; issues session ID in response headers |
| `ProbeDrives` | none | Probe Win32 drive numbers 0..maxDrive without opening any; returns discovered numbers |
| `GetServerInfo` | none | Return server version, protocol level, and OS hostname |
| `ListSessionVolumes` | required | List named temp volumes created in this session (for multi-volume remote flows) |
| `InsertMedia` | required | Swap the active virtual backend within a session (multi-volume) |
| `Ping` | required | Client-initiated keepalive — resets `LastActivity` without drive I/O |
| All other RPCs | required | Drive I/O, TOC, navigation, eject, etc. |

### TLS / HTTPS

TLS is opt-in. The base `appsettings.json` exposes only the plaintext `Grpc` endpoint on port 50551. An HTTPS endpoint on port 50552 is enabled by applying the `appsettings.Tls.json` overlay (see `appsettings.Tls.json.example` for inline certificate-generation instructions and the PowerShell single-quote password pitfall). Clients set `RemoteHostSettings.UseTls = true`; the channel uses `SocketsHttpHandler` with `SslOptions` — `HttpClientHandler` is incompatible with `GrpcChannel.ConnectAsync`. Full setup documented in `TapeServiceNET/README.md`.

### Named-volume catalog

Each session owns a `List<RemoteVirtualVolumeEntry> Volumes` on `TapeDriveSessionEntry`. Named (file-backed) temp drives are appended on `CreateTempVirtual`; `IsCurrent` is flipped on each `InsertMedia`; `BytesWritten` is updated on swap. Anonymous in-memory drives are never catalogued. `ListSessionVolumes` RPC exposes the catalog to the client so TapeWinNET can populate the volume picker in `OpenRemoteVirtualDriveWindow`.

### TempVirtualTapeDriveBackend

`TempVirtualTapeDriveBackend` (`TapeServiceNET/TempVirtualTapeDriveBackend.cs`) wraps a `VirtualTapeDriveBackend` for named temp drives: it creates a pair of temp files in the server's temp directory and deletes them (content + metadata + any initiator partition file) on `Dispose`. It forwards all `ITapeDriveBackend` members — including `LastError`, `LastErrorMessage`, `WentOK`, `WentBad` — to the inner backend so error-state delegation is transparent to callers.

---

## TapeConNET — CLI Architecture

Full reference: `docs/TapeConNET-2.0-Architecture.md` (as-built overview) and `docs/cli-reference.md` (every verb, option, and exit code). End-user docs ship embedded in the executable under `TapeConNET/Resources/Docs/` and are rendered by `tapecon docs <topic>`.

- **Verb-based CLI** built on `System.CommandLine` 2.0.7 (parse → validate → invoke, async, cancellation, auto-help) and `Spectre.Console` 0.55 for color, tables, prompts, and progress bars.
- **Verb tree** (composed in `Cli/RootCommandFactory.cs`):
  `info | format | eject | toc {export|import} | backup | restore | validate | verify | list | rename-media | rename-set | docs | demo`.
- **Shared options:** `Cli/GlobalOptions.cs` carries `--quiet` / `--no-color` plus the drive-selection set (`--drive`, `--virtual`, `--initiator`, `--in-memory`, `--capacity`, `--init-capacity`, `--log-level`); `Cli/FilterOptions.cs` carries `--filter` / `--filter-file`. Bare positional arguments are auto-classified by `Filtering/FilterResolver.cs` (FCL file → inline FCL → existing path → DOS wildcard).
- **Service layer:** `TapeConNET.TapeService` (in `Services/`) is a thin wrapper over `TapeLibNET.Services.TapeServiceBase`. All real I/O, multi-volume orchestration, TOC handling, and filter dispatch live in the shared engine.
- **UX bridge:** `Ux/IConsoleUx.cs` (with `SpectreConsoleUx` / `SilentConsoleUx`) abstracts console I/O; `Ux/ConsoleUxServiceHost.cs` is the `ITapeServiceHost` adapter that translates engine callbacks (file events, multi-volume confirms, error prompts) into `IConsoleUx` calls. Logging flows through `Logging/LoggerFactoryBuilder` + `ConsoleUxLoggerProvider`.
- **Cancellation:** `Infrastructure/CancellationHooks.cs` intercepts `Ctrl+C`. The first press requests cooperative engine cancellation; the second performs a hard abort. Verbs preserve a writable TOC where possible.
- **Exit codes:** `Infrastructure/TapeConExitCode.cs` + `TapeConException` categorize non-zero exits; `Cli/VerbHost.cs` translates exceptions into the right code.
- **Embedded docs:** `Resources/Docs/{concepts,migration-from-1.0,faq}.md` are embedded resources; `Cli/DocsCommand.cs` renders them via `IConsoleUx` (`--list`, default = `concepts`, unknown topic = `UsageError`).
- **Tests:** `TapeConNET.Tests` runs the CLI in-process via `Helpers/TapeConHost.cs` against `TempVirtualMedia` (round-trip, append, set-index, FCL filters, large nested trees, three-wave incremental chains, selective restore, validate/verify on chains, docs verb). Multi-volume scenarios that need mid-run media swaps live in `TapeLibNET.Tests` because `ConsoleUxServiceHost` cannot inject a fresh virtual media path mid-run.
- **Legacy 1.x sources** are archived under `TapeConNET/Excluded Files/` (excluded from compile) for reference only; the old DOCX → PDF docs pipeline is retired.

---

## TapeLibNET.Services — Shared Service Layer

Full reference: `docs/TapeLibNET.Services-Architecture.md`.

`TapeLibNET.Services` is the shared backup/restore engine sitting on top of TapeLibNET's
agent layer. It consolidates what were parallel `TapeService` implementations in TapeWinNET
and TapeConNET into a single engine (~3,500 lines in four partial files), eliminating ~1,000
lines of duplicated state-machine code and enabling automated round-trip testing.

### Structure

```
TapeLibNET/Services/
  ITapeServiceHost.cs                 — callback interface
  ServiceReportLevel.cs               — None | Info | Completed | Warning | Failed | Error
  ServiceOperationRequest.cs          — BackupRequest / RestoreRequest / ListRequest
  ServiceOperationResult.cs           — BackupResult / RestoreResult / ListResult
  ServiceOperationProgressHandler.cs  — ITapeFileNotifiable bridge to the host
  TapeServiceBase.cs + *.Backup/Restore/List.cs — shared engine (partial)
  VirtualDriveProber.cs               — static probe helper (no agent, no host)
  VirtualMediaDescriptor.cs / VirtualDriveProbeResult.cs / RestoreMode.cs
```

### Key types

| Type | Role |
|------|------|
| `TapeServiceBase` | Shared engine. Owns `_drive`, `_agent`, `_toc`, `SemaphoreSlim _operationLock(1,1)`, `_logger`, `_host`. Full lifecycle (`OpenDriveAsync` … `FormatMediaAsync`) and operations (`ExecuteBackupAsync`, `ExecuteRestoreAsync`, `ListContentsAsync`, `RenameMediaAsync`, `RenameBackupSetAsync`, `DeleteBackupSetsAsync`). Plain read-only state getters, no `INotifyPropertyChanged`. |
| `ITapeServiceHost` | Callback interface: `Report(level, msg, isSub)`, `Confirm`, `Select(topic, …)`, `Ask(topic, …)`, `OnServiceStateChanged`, plus structured operation prompts (`OnVolumeContinueConfirm`, `OnInsertMediaConfirm`, `OnMediaLoadRetryConfirm`, `OnFileErrorSelect`, `OnVolumeFullConfirm`, `OnInsertNewMediaConfirm`, `OnEmergencyTocExportConfirm`, `OnAskMediaName`, `OnAskBackupSetName`). |
| `ServiceStateChange` | Coarse flags: `DriveOpened`, `DriveClosed`, `MediaLoaded`, `MediaEjected`, `TocChanged`, `OperationStarted`, `OperationEnded`. Fired by every public `Task<…>` method (`Started` before the lock; `Ended` in `finally` after release). |
| `ServiceOperationProgressHandler` | Bridges `ITapeFileNotifiable` agent callbacks → `host.Report(...)`. Subclasses: `ServiceBackupProgressHandler`, `ServiceRestoreProgressHandler`, `ServiceTOCLoadProgressHandler`. |
| `VirtualDriveProber` | `static Task<VirtualDriveProbeResult> ProbeAsync(path, hint, ct)` — pure I/O, no agent, no host. Used by both apps to inspect a virtual media file before opening a drive. |

### App-side adapters

| Class | Location | Lines | Role |
|-------|----------|-------|------|
| `ConsoleUxServiceHost` | `TapeConNET/Ux/` | 143 | Routes all callbacks through `IConsoleUx`; `OnServiceStateChanged` is a no-op. |
| `WpfServiceHost` | `TapeWinNET/Services/` | 464 | Marshals every method to the UI thread via `Dispatcher.Invoke`; `Report` feeds `MainViewModel.AddLog`; holds a `ServiceRef` property to call `InsertVirtualMedia` from prompt callbacks without a circular dependency. |
| `TapeConNET.TapeService` | `TapeConNET/Services/` | 47 | Thin subclass: wires `ConsoleUxServiceHost`, exposes `OperationCancellationToken` and `CreatePatternFilter` overrides. |
| `TapeWinNET.TapeService` | `TapeWinNET/Services/` | 129 | Thin subclass: adds `INotifyPropertyChanged` and the bindable property façade for XAML bindings. |

### Design rules (summary)

- **Threading:** one `SemaphoreSlim(1,1)` per instance; host callbacks run on the worker thread holding the semaphore — WPF host marshals internally. Hard rule: never re-enter the service from the UI thread (deadlock).
- **Cancellation:** `CancellationToken` in every request record → sets agent abort flag → existing `TapeAbortRequestedException` is the internal mechanism.
- **Error reporting:** `ServiceOperationResult` (`Success`, `Outcome`, `Message`, `Error`). No throws for user-recoverable conditions; throws only for programmer errors or unexpected exceptions.
- **Logging:** single channel — `ITapeServiceHost.Report(ServiceReportLevel, string, isSubEntry)`. WPF maps `ServiceReportLevel` to its `WarningLevel` alias via `global using`.
- **`WarningLevel` in WPF:** `global using WarningLevel = TapeLibNET.Services.ServiceReportLevel` in `TapeWinNET/Models/WarningLevel.cs` — XAML bindings and `DataTrigger` values unchanged.

### Service-layer tests

Round-trip tests live in **`TapeLibNET.Tests/Services/`**:
`ServiceBaselineTests`, `ServiceIncrementalTests`, `ServiceMultiVolumeTests`, `ServiceSelectiveRestoreTests` — all extend `ServiceTestBase`.
Helpers: `TestTapeServiceHost`, `MultiVolumeTapeServiceHost`, `TempVirtualMedia` in `TapeLibNET.Tests/Helpers/`.
`TapeConNET.Tests` links `TempFileTree`, `FileComparer`, and `TempVirtualMedia` back via `<Compile><Link>` to avoid pulling in TapeLibNET.Tests' gRPC/AspNetCore dependencies.

---

## File Filtering Integration (FclNET ↔ TapeLibNET)

### ITapeFileFilter and dictionary-based selection

`TapeLibNET` defines a minimal `ITapeFileFilter` interface (`bool Matches(in TapeFileDescriptor)`) used by `TapeSetTOC.SelectFiles(filter)` where `null` means "all files match" (null-means-all convention).

**GUI restore pipeline (TapeWinNET):** File selection flows end-to-end as a `Dictionary<int, IReadOnlyList<TapeFileInfo>?>` — from MainWindow checkmarks through `TOCView.GetCheckedFilesBySet()` → `RestoreRequest.CheckedFilesBySet` → `TapeService.ExecuteRestoreAsync` → `TapeTOC.SelectFilesFromSets` → `agent.RestoreFilesFromCurrentSetDown`. No intermediate `ITapeFileFilter` conversion needed.

```
MainWindow checkmarks → TOCView.GetCheckedFilesBySet()
  → RestoreRequest.CheckedFilesBySet
    → TapeService → TapeTOC.SelectFilesFromSets(incremental, dict)
      → agent.RestoreFilesFromCurrentSetDown(combined)
```

**CLI restore pipeline (TapeConNET):** Uses the older `ITapeFileFilter`-based path via `RestoreFilesFromCurrentSet` / `RestoreFilesFromCurrentSetInc` APIs directly on the agent.

**FCL file filtering (FileFilterPane):** `FclTapeFileFilter` adapter bridges `TapeFileDescriptor` → `FclFileInfo` → `FclEvaluator.Evaluate()` for real-time filtering in the MainWindow file list. Has a single constructor accepting `FclEvaluator` and a static `ParsePatterns` helper for wildcard input.

### FileFilterPane (WPF reusable control)

`Controls/FileFilterPane` is a reusable `UserControl` embedded in the MainWindow files pane. It supports two filter input modes:

- **Pattern mode** — DOS-style wildcard filtering (`*`, `?`) with semicolon-separated patterns, entered directly in the text box.
- **Advanced mode** — Full FCL filter built via `FclFilterWindow`, a modal dialog with a visual DNF condition editor (left pane) and an FCL text editor (right pane) with bidirectional sync. The filter pane shows a read-only summary; editing requires reopening the dialog.

The pane supports two **dispatch modes** for host integration:

1. **Direct mode** — set `FilterTarget` to a `FilteredFileList`. The pane applies the filter directly (sets `FilterTarget.Filter`) and awaits completion, then calls `FilterStateChanged` with a restore delegate. Used by `MainViewModel` (main window).
2. **Callback mode** — set `FilterRequested`. The host receives the `FclEvaluator` + restore delegate and applies the filter itself. Available for future use by other hosts that manage filtering themselves.

Direct mode takes priority when `FilterTarget` is non-null. The pane captures its full UI state (text, advanced expression, window layout) into the restore delegate for both apply and disable, so the filter definition survives navigation even when disabled.

#### Multi-set ("Apply to all") extension

Both modes can optionally operate across **all backup sets on the current tape** via the "all sets" checkbox, which appears when `HasMultipleSets` is `true`. The feature adds two orthogonal concerns:

- **`AllSetsFilterRequested` callback** (wired in `MainWindow.xaml.cs`) — called instead of (or in addition to) the normal single-set path when the checkbox is checked. The host (`MainViewModel.OnAllSetsFilterRequested`) receives the `FclEvaluator?` and restore delegate, then:
  1. Eagerly applies the filter (or `null` to disable) to every already-materialized `BackupSetView` in `TOCView.ExistingViews`, awaiting all async `FilterTask`s in parallel.
  2. Stores or clears `TOCView.PendingGlobalFilter` so that any set visited *later* (lazy creation) automatically inherits the filter.
- **`TOCView.PendingGlobalFilter`** — a `PendingGlobalFilterRecord(FclEvaluator?, Func<Task>?)` record. `GetOrCreate(setIndex)` applies it to newly created `BackupSetView`s. `BuildBackupSetItemList()` force-materializes all unvisited set views (to get correct media-level statistics) **only** when this record is non-null, avoiding unnecessary work otherwise.

The "all sets" checkbox is mirrored identically in `FclFilterWindow` (the advanced FCL editor), so the same global-apply semantics are available from both filter entry points. Disabling globally clears the filter on every set unconditionally, regardless of whether the individual sets had different filters before.

### FilteredFileList — Centralized Async Filtering (`TapeWinNET/Utils/`)

`FilteredFileList` is the standard, reusable async filtering mechanism throughout TapeWinNET. It wraps any `IReadOnlyList<TapeFileInfo>` source and centralizes three concerns that were previously scattered across multiple ViewModels:

1. **Async filter computation** — setting `Filter` (an `ITapeFileFilter?`) cancels any in-progress run and starts a new `Task.Run` computation. Setting `null` resets synchronously. `FilterTask` is awaitable; `FilterCompleted` fires on the UI thread when the run finishes.
2. **Checked (selected) state** — a `HashSet<TapeFileInfo>` stores which files are checked for restore. `IsChecked`, `SetChecked` (single and batch), `SetFilteredChecked`, `SetAllChecked`, `ClearChecked`.
3. **Incremental statistics** — `CheckedCount`, `CheckedTotalSize`, `FilteredCheckedCount`, `FilteredCheckedTotalSize`, `AreAllFilteredChecked` (tri-state `bool?`). Single-item changes update stats incrementally; bulk changes recompute from scratch.

It also implements `IReadOnlyList<TapeFileInfo>` (the filtered view) and `INotifyPropertyChanged`, so instances can chain as source for another `FilteredFileList` and bind directly in XAML.

**Thread model:** `Filter` setter and all checked-state methods must be called from the UI thread. Filter computation runs on the thread pool; all `PropertyChanged` and `FilterCompleted` notifications fire on the UI thread via the captured `SynchronizationContext`.

**Usage across the app:**
- `MainViewModel` — one `FilteredFileList` per backup set, owned by the corresponding `BackupSetView` inside a session-level `TOCView`. `FileListItem` proxies hold an owner reference and delegate `IsCheckedForRestore` to it. See **TOCView / BackupSetView** below.
- `BackupSetListItem` — lightweight display model for the RestoreWindow set list. Does *not* own a `FilteredFileList`. Tri-state `IsCheckedForRestore` (`bool?`) for per-set selection. `SelectedFileCountFormatted` and `TotalSizeFormatted` properties for the compact RestoreWindow display. `CheckedFileCount` tracks per-file selections pushed from the MainWindow via `OnFileCheckChanged`.

### TOCView / BackupSetView — Per-Session Data Model (`TapeWinNET/Models/TOCView.cs`)

The `TOCView` / `BackupSetView` pair formalizes the data model for backup-set file content, decoupling it from the tree UI (`TapeTreeItemViewModel`).

**`BackupSetView`** — per-set snapshot, encapsulates:
- `SourceFiles` (`IReadOnlyList<TapeFileInfo>`) — the resolved file list (flat from `TapeSetTOC`, or merged incremental chain).
- `FilteredFiles` (`FilteredFileList`) — async filtering + checked state over `SourceFiles`.
- `SavedFilterState` (`Func<Task>?`) — opaque restore delegate from `FileFilterPane`. Stored per set so the filter definition and pane UI state survive tree navigation, even when the filter is disabled.
- Lazy `FileListItem` dictionary — created on first `BuildDisplayList(showFullPath)` call, refreshed when the full-path toggle changes.
- `MigrateCheckedState(previous)` — carries over checked items when a view is replaced (e.g. `ShowIncrementalSets` toggle).

**`TOCView`** — session-level container:
- Wraps a `TapeTOC` and owns a `BackupSetView?[]` indexed by 1-based set index.
- `GetOrCreate(setIndex, showIncrementalSets)` — returns the cached view if the incremental-view flag still matches, otherwise creates a new one with checked-state migration.
- `GetAllCheckedFiles()` — aggregates checked items across all populated set views.
- `GetCheckedFilesBySet()` — builds a `Dictionary<int, IReadOnlyList<TapeFileInfo>?>` for `TapeTOC.SelectFilesFromSets`. `null` value = all files in set, non-null = specific checked files.
- `GetTotalCheckedCount()` — total checked file count across all sets.
- Lives on `MainViewModel` as `_tocView`; the currently displayed set is `_currentSetView`.

**Data flow:**
```
TapeTOC → TOCView.GetOrCreate(setIndex) → BackupSetView
  BackupSetView.FilteredFiles.Filter = FclTapeFileFilter  → async computation
  BackupSetView.BuildDisplayList(showFullPath) → List<FileListItem> → ListView binding
  BackupSetView.SavedFilterState = FileFilterPane restore delegate
```

**Updates since encryption (Phase 7):**
- `SourceFiles` is a **copy** of the set's file references, taken when the view is created — locking a set empties the
  live list, never one on screen.
- A set without a view (locked, or unlocked since) can be **checked as a whole**; the record is keyed by the set object,
  so a delete or a new backup never hands the check to another set. A whole-set check of a set unlocked since becomes
  "all files checked" when its view is first created.
- `TOCView.Refresh()` carries every view of an unchanged set over (checks, filter, saved filter state); a replaced or
  deleted set's view goes. `ResetTree(keepTocView: true)` is the only way a tree rebuild keeps the view.
- File lists come from `TapeTOC.GetSetFiles(i, resolveIncremental)` — the TOC's cursor is never moved by the UI.


**`TapeTreeItemViewModel`** is now purely UI/navigation — it carries display name, icon, set index, and children, but no data-model fields. The `Tag` property can store an opaque reference, but `FilteredFiles` and `SavedFilterState` have moved to `BackupSetView`.

#### The TOC barrier (MainViewModel.TocBarrier.cs)

`TapeWin` never reads the TOC while a service operation holds it — "don't open the mixer while it runs":
- `ServiceStateChange.TocChanged` only **marks the views stale**; it never reads the TOC.
- The refresh runs when IsBusy turns false (the awaited service call has released the TOC), or — for TOC changes
  outside a busy scope, e.g. adopting a recovered TOC — when OperationEnded arrives.
- `RefreshAfterTocChange` rebuilds tree and panes and puts the selection back: the same set by object, else the media
  node; a volume change always shows the media node. Backup asks for the media view on purpose.
- `AssertTocQuiet()` (debug) in every TOC-reading method, backed by `TapeServiceBase.IsOperationRunning`.

#### Selection model (MainViewModel.Restore.cs, SelectionText.cs)

One selection, computed once per change by `ComputeRestoreSelection`, feeds the Restore / Validate / Verify texts, their
enabled state, `StartRestore` and the status bar:

| Type | Source | Used when |
|---|---|---|
| 1 Checked | file and set checkboxes (`TOCView`), incl. locked sets checked as a whole | anything is checked |
| 2a Tree set | the set selected in the tree | nothing checked, set view |
| 2b Highlighted | the rows highlighted in the sets list (Ctrl/Shift) | nothing checked, media view |
| 3 All sets | — | nothing else |

Texts: "Restore 195 files selected from 2 sets…", "…; 1 set locked", "Restore 3 locked sets…". While a selection
exists the status bar shows it with its size in place of the media line. Locked sets stay selectable — restoring them is
how an encrypted set is restored (the service, later the unlock dialog, asks for the password).

#### Media usage bar (`MediaUsageBarPresenter`, `MediaUsageBarControl`)

- **Fed by the service**: `TapeServiceBase.DescribeUsage()` — the same figures the media sheet formats (sets on tape, TOC
  reserve or partition with the TOC's size, writable space). The bar never reads the TOC.
- **What-if layers** stay in the windows: `BackupWindow` drops replaced sets and adds the pending one (and the pending
  TOC); `DeleteBackupSetsWindow` marks the sets to be deleted. "Writable afterwards" is computed in the base presenter.
- **Scale**: sets are drawn to scale, each at least 4 px. Writable space is capped at 1 × the content width, the TOC
  at 0.25 ×; a capped segment gets a zigzag on its outer edge and "(not drawn to scale)" in its tooltip.
- Several highlighted sets are framed at once.

---

## TapeWinNET — WPF App Architecture

_The TOC barrier, selection model and usage bar sections move to TapeWinNET-2.0-Architecture when that is written._

### MVVM pattern

- **`ViewModelBase`** — `INotifyPropertyChanged` base with `SetProperty`.
- **`MainViewModel`** — split across partial classes:
  - `MainViewModel.cs` — core: tree management, TOCView ownership (`_tocView`, `_currentSetView`), property/file/set display, logging helpers, virtual drive
  - `MainViewModel.Backup.cs` — backup commands, progress properties, backup dialog flow
  - `MainViewModel.Restore.cs` — restore/validate/verify commands, progress properties, restore dialog flow
- **Commands**: `AsyncRelayCommand` (async), `RelayCommand` (sync). All check `IsBusy` for canExecute.
- **Dialog ViewModels**: `NewBackupSetViewModel`, `RestoreViewModel`, `OpenVirtualDriveViewModel`, `FclFilterWindowVM` — each with OK/Cancel callbacks.
- **`RestoreViewModel`** — compact confirmation dialog (376 lines). Displays pre-selected backup sets with tri-state select-all, aggregate file/size stats, and `RestoreRequest` output. `ExecuteStart` builds a `Dictionary<int, IReadOnlyList<TapeFileInfo>?>` with `null` values (all files) for each checked set. The MainWindow `StartRestore` callback merges this with per-file selections from `TOCView.GetCheckedFilesBySet()` before passing to `TapeService`.
- **`RestoreRequest`** — record: `(Mode, CheckedFilesBySet, Incremental, TargetDirectory, RecurseSubdirectories, HandleExisting)`. `CheckedFilesBySet` is the primary data carrier — no separate `SetIndexes` or `FileFilter` fields.

### TapeService (service layer)

`TapeWinNET.TapeService` is a thin subclass of `TapeServiceBase` (129 lines). It adds
`INotifyPropertyChanged` and the bindable property façade for XAML bindings. All backup,
restore, list, and lifecycle logic lives in `TapeServiceBase` in `TapeLibNET.Services`.
`WpfServiceHost` (464 lines) bridges the host callbacks to the UI thread and `MainViewModel`.
See **TapeLibNET.Services — Shared Service Layer** above for the full architecture.

### Structured logging — LogEntry + WarningLevel

`WarningLevel`, `LogEntry`, and `WarningLevelHelper` live in `Models/LogEntry.cs`:

```csharp
public enum WarningLevel { None, Completed, Info, Warning, Failed, Error }

public record LogEntry(WarningLevel Level, string Message, bool IsSub, DateTime Timestamp)
{
    public string DisplayText { get; }              // always with timestamp
    public string FormatDisplayText(bool showTimestamp); // shared by converter + clipboard copy
}
```

- Icons come from `WarningLevelHelper.GetIcon(Level)`: ✓ ℹ ⚠ ✗ ⚠ (per level)
- Non-sub entries show icon + level-based foreground color
- Sub entries show no icon, default color, 16px left margin indent
- Service-level `Log`/`LogInfo`/`LogOk`/`LogWarn`/`LogErr` helpers in `TapeService.cs` emit via the `LogMessageReceived` event
- Local log helpers (`logOk`, `logInfo`, `logFail`, `logErr`, etc.) are defined at the top of `ExecuteBackupAsync`/`ExecuteRestoreAsync` with `#pragma warning disable CS8321` for unused variants

**`MainViewModel.Log.cs`** — dedicated partial class owning all log pane state and behavior:

- **Batched ingestion** — `ConcurrentQueue<LogEntry>` + `DispatcherTimer` (150 ms) flushes buffered entries to the UI in batches. `AddLog` / `LogInfo` / `LogOk` / `LogWarn` / `LogErr` helpers enqueue from any thread.
- **Smart pruning** — 10K cap, 8K target. Priority-based removal: None → Info → Completed → Warning → Failed → Error, preserving high-severity entries as long as possible.
- **Severity filtering** — `ICollectionView` with filter predicate driven by four checkboxes (`ShowLogInfo`, `ShowLogCompleted`, `ShowLogWarning`, `ShowLogError`) plus a `ShowLogDetails` toggle. Filter sub-pane with colored checkboxes using `WarningFg.*` brushes. `LogPaneHeader` shows "visible / total" when filtered.
- **Timestamp toggle** — `ShowTimestamps` controls display via `LogDisplayTextConverter` (persisted).
- **Auto-scroll lock** — `IsAutoScrollEnabled` + `RequestAutoScroll` event. `_suppressScrollCheck` flag distinguishes programmatic `ScrollIntoView` from user scrolls; cleared at `DispatcherPriority.ContextIdle`.
- **Save Log to File** — writes all `LogMessages` to a text or CSV file (UTF-8 BOM). Format detected by extension.
- **Mirror Log to File** — toggle command: opens a `StreamWriter` (AutoFlush) and writes each flushed entry in real time. `MirrorLogMenuHeader` swaps between "Mirror Log to File…" / "Stop Mirroring Log". `LogPaneHeader` appends `[mirroring to 'file']` when active. CSV mode writes header row; text mode writes session banners.
- **Copy** — `ApplicationCommands.Copy` on the `ListBox` with `SelectionMode="Extended"`. Copies selected entries via `FormatDisplayText(showTimestamp)`, joined by newlines.
- **File output formats** — `.log`/`.txt` use `FormatLogLine` (`[HH:mm:ss] [LVL] message` with ASCII-safe tags), `.csv` uses `FormatLogCsv` (RFC 4180: `Timestamp,Level,Detail,Message`). Format shared by Save and Mirror.
- **Persisted state** — `ShowTimestamps`, four filter bools, `LogFilterPaneWidth` saved in `AppSettings`.

### Remote host integration

`MainViewModel.Remote.cs` is a dedicated partial class that owns the entire remote-host session state and commands in TapeWinNET:

- **Session state** — `_remoteHostSettings` (`RemoteHostSettings?`), `_remoteServerHostName`, `_remoteServerVersion`, `_remoteProtocolLevel`. `IsRemoteConnected`, `RemoteMenuHeader`, `RemoteStatusLabel`, and the individual `RemoteHost` / `RemoteServerVersion` / `RemoteTransportLabel` properties are derived from these and drive all menu, status-bar, and Drive Properties pane bindings.
- **Commands** — `ConnectToRemoteHostCommand` (opens `ConnectToRemoteHostWindow`), `OpenRemoteVirtualDriveCommand` (opens `OpenRemoteVirtualDriveWindow`), `DisconnectRemoteHostCommand`, `FormatRemoteVirtualDriveAsync` (forced-Create path through the same dialog). `DisconnectRemoteHost()` closes any open remote drive, disposes the backend, nulls the three state fields, and raises `PropertyChanged` for all bindings. It is called at the top of every local drive open path and from the `Window.Closing` handler.
- **`ConnectToRemoteHostWindow` / `ConnectToRemoteHostViewModel`** — two-field (host, port) dialog with TLS checkbox and inline error panel. `ConnectCommand` calls `GetServerInfo()` on a `Task.Run` thread; `IsConnecting` disables controls during the probe; on success `ConnectedSettings` / `ConnectedServerHostName` / `ConnectedServerVersion` are read by `MainViewModel.Remote.cs`. Checking `Use TLS` auto-switches the port between the plaintext (50551) and TLS (50552) defaults when the other default is still in effect.
- **`OpenRemoteVirtualDriveWindow` / `OpenRemoteVirtualDriveViewModel`** — unified Open/Create dialog. Inherits `VirtualDriveConfigViewModelBase` (shared with `OpenVirtualDriveViewModel`). Two top-level radio-button modes: **Open existing** (volume picker `ComboBox` bound to `AvailableVolumes` / `SelectedVolume`; all configuration fields become read-only and are populated from the chosen `RemoteVirtualVolumeInfo`) and **Create new** (full preset / capacity / block-size / initiator-partition controls). `LoadVolumesAsync()` calls `TapeServiceBase.ListRemoteSessionVolumesAsync()` off the UI thread on dialog open; `PreSelectVolume(name)` pre-selects by name for restore prompts.
- **Remote drive submenu** — `RemoteDriveMenuItems` (`ObservableCollection<object>`) holds `DriveMenuItem` records and native WPF `Separator` instances (rendered as clean separators via `IsItemItsOwnContainer`). `BuildInitialRemoteSubmenu()` populates Drive 0, "Scanning drives…", Specify…, Open Remote Virtual Drive…, and Disconnect immediately on connect; `ProbeRemoteDrivesAsync` inserts drives 1–9 and removes the placeholder after a single `ProbeDrives(9)` RPC.
- **Tree-view remote indicator** — `TapeTreeItemViewModel.IsRemote` and `RemoteHost` flags. Remote drive items are displayed in `WarningFg.Completed` (green) via a last-priority `DataTrigger` in the `HierarchicalDataTemplate`. Tooltip shows host:port, server hostname, and version. The Drive Properties pane gains a collapsible **Remote Connection** section (host, server hostname, version, protocol level, transport) visible only when `IsRemote = true`.
- **Status bar** — a `StackPanel` segment whose `Visibility` is bound to `RemoteStatusLabel` via `NullToVisibilityConverter`; shows `"Remote: host:port"` while connected.
- **`WpfServiceHost` media-change prompts** — both `OnInsertMediaConfirm` (restore swap) and `OnInsertNewMediaConfirm` (backup overflow) branch on `svc.IsRemoteDrive`: they open `OpenRemoteVirtualDriveWindow` in the appropriate forced mode and call `svc.InsertRemoteVirtualMedia(vmd, caps, mode)` (synchronous overload, safe inside media-change callbacks that already hold `_operationLock`).
- **Auto-disconnect** — opening any local drive silently calls `DisconnectRemoteHost()` first and logs "Disconnected from remote host — local drive opened." IO speed controls and the Format path are gated on `IsVirtualDrive && !IsRemoteDrive`.

### UI conventions

- **App.xaml resources**: Centralized `WarningBg.*`, `WarningBr.*`, `WarningFg.*` brushes for all warning levels.
- **Log pane**: `ListBox` with Consolas 11pt, `SelectionMode="Extended"`, `DataTemplate` typed to `LogEntry`, `MultiDataTrigger` for level-based coloring (only non-sub entries), `DataTrigger` for sub-entry indent. Severity filter sub-pane with `GridSplitter`. Top-level "Log" menu + context menu with Copy, Auto-scroll, Timestamps, Filter, Save, Mirror, Clear.
- **Tree view**: Drive → Tape → BackupSets, with `TapeTreeItemViewModel`. Sets listed newest-first.
- **Content pane**: Switches between `DriveInfo`, `MediaInfo`, `BackupSetInfo` via `ContentPaneType` enum.
- **Progress**: Backup/Restore each have their own progress panel with percent bar, text, current-file display, abort button.
- **Set indexes**: Dual display format `#{standard} | {alt}` where standard counts up from oldest (1-based) and alt counts down from newest (0, -1, -2...).
- **File filtering**: `FileFilterPane` user control with dynamic stats in the GroupBox header (e.g. `"Files (1,234 \u2192 567 filtered \u2192 42 selected)"`), filter state persistence across tree navigation, tri-state select-all checkboxes for both files and backup sets.
- **After an operation** the view stays where it was (the same set, by object); backup and any volume change show the
  media node.
- **Series TOC** (after a multi-volume restore that ended on another volume): the tape node reads
  "⚠ [series TOC — reread to edit]", the status bar says so, and `TapeWin` offers to read the loaded cartridge's TOC.
- **Context menus**: the sets list has its own (Restore / Validate / Verify, Rename Set — F2 there); Rename acts on the
  highlighted row, enabled for exactly one.
- **RestoreWindow**: "Include incremental chain" enabled only for an incremental (or locked) set; Start disabled for an
  empty target folder.

---

## Throughout the Project: Coding Conventions

- **C# 12 / .NET 8** features: primary constructors, collection expressions (`[]`), file-scoped namespaces, records, `required` members where appropriate. Prefer primary constructors where applicable.
- Provide **comments**, especially to match existing style, introduce new functionality sections, or explain complex logic.
- For **multi-line comments**, indent the comments on the following lines by an additional space.
- **Maximize reuse** of existing code, avoid duplication of functionality, ensure consistent behavior and UX throughout the project. Place common functionality in a helper method or class.
- **Constants** for commonly used values, repeated string literals, magic numbers, and formatting patterns.
- **Nullable** usage practice: apply and follow consistently, minimize overriding with `!` unless absolutely necessary - always explain such ab exception in a comment.
- **Existing libraries only** — no new packages without necessity.
- **Naming**: PascalCase for public members, `_camelCase` for private fields (`m_mfcStyle` in TapeLibNET for historical reasons), `camelCase` for local functions/variables.
- **`Helpers.BytesToString` / `Helpers.BytesToStringLong`** from `Windows.Win32.System.SystemServices` for human-readable byte sizes.

---

## What's Been Implemented

- ✅ Full backup workflow (single & multi-volume, incremental, append/overwrite, filemarks/blob mode)
- ✅ Full restore/validate/verify workflow (single & multi-volume, incremental chain traversal, file patterns)
- ✅ Unified `TapeFileStatistics` across library → CLI → GUI (no duplicate counting)
- ✅ `TapeLibNET.Services` shared service layer: `TapeServiceBase` + `ITapeServiceHost` + adapters (`ConsoleUxServiceHost`, `WpfServiceHost`) + `ServiceOperationProgressHandler`. Both apps reduced to thin subclasses. `rename-media` / `rename-set` CLI commands. 140 round-trip tests in `TapeLibNET.Tests/Services/`. See `docs/TapeLibNET.Services-Architecture.md`.
- ✅ Structured `LogEntry`-based logging with `WarningLevel` icons, colors, sub-entry indentation. Full log pane: batched ingestion, smart pruning (10K cap), severity filtering, auto-scroll lock, timestamp toggle, save/mirror to file (text + CSV), copy, clear. `MainViewModel.Log.cs` partial class. Types in `Models/LogEntry.cs`.
- ✅ Virtual drive support with IO speed simulation
- ✅ New Backup Set dialog, Restore dialog, Open Virtual Drive dialog
- ✅ FCL language: lexer, parser, validator, evaluator, formatter, pipeline API (469+ tests)
- ✅ FCL AI translator: natural language → FCL via LLM, with tool-calling and direct modes, provider auto-discovery
- ✅ Advanced file filtering integration: `FclTapeFileFilter` adapter bridging FclNET → `ITapeFileFilter` for MainWindow file list filtering and TapeConNET restore
- ✅ `FileFilterPane` reusable control: pattern mode (wildcards) + advanced mode (`FclFilterWindow` with visual DNF editor and FCL text editor)
- ✅ MainWindow file filtering: filter-as-you-type for backup set files with dynamic stats header, filter state persistence across navigation
- ✅ RestoreWindow: compact 2-column confirmation dialog (720×420) with set table (tri-state checkboxes, Selected/Size columns) and stacked options panels
- ✅ `FilteredFileList` centralized async filtering: single class in `TapeWinNET/Utils/` replacing duplicated filter + checked-state + statistics infrastructure across `MainViewModel`, `BackupSetListItem`, and `RestoreViewModel`
- ✅ `TOCView` / `BackupSetView` data model: per-session container decoupling file-list data (source files, filtered view, checked state, filter persistence) from the tree UI (`TapeTreeItemViewModel`). `FileFilterPane` dual-mode dispatch (direct + callback) with filter state preserved across navigation even when disabled.
- ✅ End-to-end dictionary-based restore selection: `Dictionary<int, IReadOnlyList<TapeFileInfo>?>` flows from MainWindow checkmarks → `TOCView.GetCheckedFilesBySet()` → `RestoreRequest` → `TapeService` → `TapeTOC.SelectFilesFromSets` → `RestoreFilesFromCurrentSetDown`. No intermediate `ITapeFileFilter` conversion.
- ✅ TapeLibNET file selection infrastructure: `TapeTOC.SelectFilesFromSets`, `SelectFilesForOneSet`, `PickFilesByName` — side-effect-free, dictionary-based multi-set selection with incremental chain traversal
- ✅ MainWindow restore/validate/verify: dynamic command text reflecting checked sets/files, tri-state set checkboxes propagating to `FilteredFileList`, per-file check changes pushing back to `BackupSetListItem` tri-state, `RestoreAllSetsCommand` for quick access
- ✅ Remote tape drive integration: `TapeServiceNET` gRPC server (session registry, idle reaper, named-volume catalog, TLS overlay), `RemoteTapeDriveBackend` client (`TapeLibNET.Remote`), `TapeServiceBase.Remote.cs` service-layer partial, full TapeWinNET UX (Connect dialog, Open/Create remote virtual drive dialog with Open-existing volume picker, remote submenu with drive probing, tree indicator, status bar, auto-disconnect). Multi-volume remote backup/restore with `WpfServiceHost` media-swap prompts. 1,569+ tests including four-fixture remote backend suite and catalog-driven multi-volume round-trip.
- ✅ Per-file software compression (ZSTD): `TapeCompression { None, Hardware, Software }` per-set mode + level stored in `TapeSetTOC`; per-file `TapeFileCodec { Stored, Zstd }` flag in `TapeFileInfo`; `ProbingCompressionStream` with 128 KiB probe window and auto store-fallback for incompressible data; hardware compression interlock via `TapeDrive.SetHardwareCompression`; hash always over uncompressed bytes; `CompressionPreset` parse/display helper shared by WPF and CLI; 20 targeted round-trip tests + large-file theories. Full design: `docs/Design-Compression.md`. UI exposure (WPF BackupWindow, CLI `--compression`) is pending.
- ✅ Media header — one-block cartridge identity: a 16 KiB framed BOM record on every formatted medium
  carrying MediaId / Volume / TocPlacement, written by the agent (format + fresh volume) and evaluated by
  the service into typed verdicts with context-typed host prompts. Ends the end-of-data churn on
  calibration / unidentified cartridges, verifies identity before every destructive operation, and lets
  backup and calibration recognize each other's media. Shared `TapeHeaderBlock` primitive; mixed
  legacy/headed multi-volume series restore correctly. WPF calibration-cartridge pane + Inspect Media,
  calibration-aware virtual-drive probe, CLI list/info integration. Full design: `docs/Design-TapeHeader.md`.
- ✅ On-tape format 2.1 — self-describing tagged records with CRC-64, legacy read-only forever, mixed media, Scan Media integration, 2.1 goldens. Full design: docs/Design-FormatV21.md.
- ✅ Backup set headers — verified set navigation and verified destructive writes: a 16 KiB
  framed record at the head of every set carrying identity + indices, checked on every set
  access and self-corrected on recoverable drift; extended to the overwrite and delete paths
  (no `Match`, no write), with a two-stage recovery — relative delta, then re-navigation from
  begin-of-content — shared by every agent, so a cartridge with a damaged tail is repairable
  instead of merely diagnosable. Set-level anomaly channel with host prompts, per-operation
  statistics and an actionable closing recommendation. `DeleteBackupSetsExAsync` distinguishes
  a refusal from a partial failure. ~1,000 new tests (3,500 total). Full designs:
  `docs/Design-SetHeader.md`, `docs/Design-SetHeader-VerifiedWrite.md`.
- ✅ `TapeWin` selection model: four selection types, one computation, set counts and locked sets in the texts, the
  selection in the status bar; Restore processes exactly the sets checked in its own window.
- ✅ TOC barrier: no TOC access during a service operation; refresh at the end, selection and view kept.
- ✅ Media usage bar fed by the service's usage figures; compressed background segments; multi-set highlight.
- ✅ Series TOC after multi-volume restore: flagged, writes refused, reread offered (`Design-MultiVolume` §5.5).
- ✅ TOC volume queries without the cursor (`Design-MultiVolume` §1.1).

## What's Next (Planned)

- `TapeWinNET`: Additional UI polish and workflow refinements
- `TapeLibNET`: Polishing, validation, & hardening of the core functionality, while using and expanding `TapeLibNET.Tests`
- `TapeConNET`: ✅ Consider switching to classes from the top-level program structure.

- `TapeWinNET`: UI enhancement features
1. ✅ Log export / clear — Full log pane with batched ingestion (10K cap, smart pruning), severity filtering, auto-scroll lock, timestamp toggle, Save Log / Mirror Log to file (text + CSV), copy (Ctrl+C, multi-select), clear. `MainViewModel.Log.cs` partial class, top-level Log menu + context menu.
2. ✅ File filter/search in the backup set table — `FileFilterPane` with pattern mode (wildcards) and advanced mode (full FCL via `FclFilterWindow`). Dynamic stats in the GroupBox header, filter state persistence across tree navigation.
3. ✅ Advanced file filtering for Backup — Integrate the `FileFilterPane` into the Backup workflow (New Backup Set dialog or pre-backup file selection) to allow FCL-based filtering of which files to include in a backup operation.
4. ✅ Window state persistence — Remember window size, position, splitter proportions, and the last-opened drive number between sessions. JSON serializer based implementation in `%LocalAppData%\TapeWinNET\`.
5. [?NEEDED?] Operation-complete notification — A FlashWindowEx or system notification when a long backup/restore finishes while the window is in the background. Tape operations can run for hours; easy to miss completion.
6. ✅ Delete most-recent backup set(s) — Removing the newest set(s) from the TOC (the library likely supports this via TapeTOC manipulation + TOC rewrite). Useful to make space on the media or when the last backup was accidental or corrupt.
7. ✅ Capacity usage bar — A small visual bar in the Media properties or status bar showing used/remaining as a colored segment bar, broken down by set. Quick situational awareness without reading numbers.