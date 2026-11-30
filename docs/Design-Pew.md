# Design-Pew — Programmable Early Warning in the logical-EW engine

_Little sister of Design-RemainingAndEw (its deferred "Phase 2 — PEW") and Design-TocReserve. Status: **Phases 0–1
done** (F1–F7 fixed, F10 confirmed and fixed, EW engine extracted — see §3.1, §7.4); PEW itself (Phases 2–7) not
started; §11 is the plan, §12 the decisions still open._

## 0. Problem and goal

TOC-in-set layouts stop content while room for both TOC copies remains (Design-TocReserve). `TapeDrive` derives that
stop — the **logical early warning (EW)** — from two regimes (Design-RemainingAndEw Part 2):

- **Before the drive's physical EW:** the driver's `ReportedRemaining`, polled every `RemainingPollInterval` and mapped
  through a calibration curve (measured, or a-priori). Imprecise; the LTO-4 over-reports by ~28 GB at EOM.
- **After physical EW:** a byte count, `EwToEomDistance − BytesAfterPhysicalEw()`. Precise — but only as good as the
  runway `EwToEomDistance` (measured by calibration, or the a-priori 3 % of capacity on LTO-4+).

SSC-3/4 **Programmable Early Warning (PEW)** lets the host place a second physical landmark at a chosen distance
*before* EW. This design adds PEW where it buys safety or simplicity, keeps the drive layer clean, emulates PEW on the
virtual drive, and verifies our understanding of PEW on real hardware.

**Goal:** on PEW-capable drives, the logical-EW decision no longer depends on the driver's `ReportedRemaining` at all —
it is byte-counted from physical landmarks end-to-end — and a missed EW is caught. On other drives nothing changes.

**Out of scope:** TOC-in-partition (no reserve, Design-TocReserve §9 — PEW stays disarmed there); a pre-backup "will it
fit?" forecast; using PEW on read.

### Invariants

| # | Invariant |
|---|---|
| PW-1 | **Safe.** The logical EW never fires later than the point where the TOC reserve still fits ahead of EOM, under the same runway assumption as today (TR-1). PEW may only move the decision *earlier* or replace an estimate by a byte count. |
| PW-2 | **No regression.** A drive without PEW support (or with PEW disabled) makes bit-for-bit the same decisions as today. |
| PW-3 | **Conservative conversions.** Both directions use the smaller unit (10⁶ B) until hardware test H4 settles it: PEWS units → host bytes gives a lower bound (minus the report lag); host bytes → PEWS units rounds *up*, so the zone is at least as large as asked whichever unit the drive uses. |
| PW-4 | **Hygiene.** PEWS is armed only while a reserve is armed on this handle, never saved (SP=0), and cleared on reserve 0, unload and close. Another application never inherits our PEWS. |
| PW-5 | **Reserve-independent in the common case.** PEWS does not follow the TOC reserve unless the reserve exceeds the runway; no MODE SELECT mid-set otherwise. TR-3 and TR-4 hold unchanged. |
| PW-6 | **PEW is never surfaced to callers as EW.** It is a landmark the strategy consumes; `IsEarlyWarning` is still the logical EW. |
| PW-7 | **Emulation is opt-in.** A virtual EW profile without the PEW flag behaves exactly as today. |

### Vocabulary (the "pew" ambiguity)

The codebase and docs were audited for "PEW"/"pew" (code: `TapeDriveWin32Backend*`, `TapeDrive`, the virtual and remote
backends, tests; docs: all `Design-*.md`). **No place uses PEW for the physical (built-in) EW** — `pew` always means
*programmable*, `physicalEw` always the drive's fixed EW. The one near-miss is Design-RemainingAndEw l.132 ("the
backend's physical PEW/EW"), where "physical" qualifies both drive-side signals against the *logical* EW. Kept from here
on:

| Term | Meaning |
|---|---|
| **EW** / physical EW | the drive's fixed early warning (SSC "early-warning"), position set by the format/firmware |
| **PEW** | programmable early warning: entry into the PEWZ, `PEWS` units of native capacity before EW |
| **PEWS** | the Programmable Early Warning Size field (mode page 10h/01h, bytes 6–7) |
| **logical EW** | `TapeDrive.IsEarlyWarning` — the caller's reserve reached (Design-RemainingAndEw Part 5) |
| **runway** | `EwToEomDistance` — host bytes writable from EW to hard EOM |
| **landmark** | a physical signal's first position on the current pass (EW anchor, PEW anchor) |

## 1. What PEW is — the facts

Sources: T10 05-423r3, **07-218r3** (PEW), 08-388r0 (PEWZ vs REW); HPE LTO-8/9 interface guides; two independent
implementations — IBM/LTFS (`libltfs/tape.c`) and mhvtl (`usr/mode.c`, `usr/ssc.c`). Confidence: **C** = confirmed by
the standard plus an implementation, **I** = inferred, **?** = unknown → hardware test (§10.2).

| # | Fact | Conf. |
|---|---|---|
| S1 | PEWZ is a zone whose EOP side is **at EW** and which extends towards BOP by PEWS. **PEW always trips before EW — never after it.** | C |
| S2 | PEWS: page 10h, subpage 01h (Device Configuration Extension), **page bytes 6–7, big-endian**, "megabytes of native capacity". Page length 1Ch. Same page holds TapeAlert control, WRITE MODE, encryption bits → read-modify-write is mandatory. | C |
| S3 | Unit: "megabyte" is not defined for this field. HPE quotes native capacities in SI (10⁶); mhvtl computes in 2²⁰. The two differ by **4.86 %**. | ? (H4) |
| S4 | Crossing into PEWZ on WRITE / WRITE FILEMARKS: CHECK CONDITION, NO SENSE, **EOM = 1**, ASC/ASCQ **00h/07h**. Not terminated, no synchronize. ERASE was dropped from the list (08-388r0). | C |
| S5 | Reported **once per transition**; if pre-empted by another exception, the next GOOD write in the PEWZ reports it. Re-entry after repositioning before PEWZ reports again. | C (once) / I (re-entry, H7) |
| S6 | Changing PEWS while already inside the new PEWZ: mhvtl is level-triggered (reports on the next write); the standard is silent. | ? (H7) |
| S7 | READ POSITION short form: **BPEW** = in PEWZ or past EW (0 if PEWS = 0 or LOLU); **EOP** = between EW and end of partition. | C |
| S8 | REW (page 10h, not the subpage) has no effect in the PEWZ. | C |
| S9 | Capability probe: MODE SENSE page 10h/01h with **PC = 01b (changeable values)** → non-zero mask at bytes 6–7 ⇔ PEWS settable (mhvtl implements exactly this). | C |
| S10 | Generations: specified 2007, first shipped widely on LTO-5; some LTO-4 firmware reportedly offers it; IBM TS11xx later. Not to be inferred from the generation. | I (H1) |
| S11 | Persistence/scope: LTFS sets SP only on IBM drives and re-reads PEWS at every open → treat as volatile per session. Per-partition behaviour and "BOP required for MODE SELECT" undocumented. | ? (H2, H3, H9) |
| S12 | Accuracy: no tolerance is published. Trip points are data-set based (IBM LEOT text). The host learns of a crossing only when a later command completes, so the report **lags** the physical crossing by up to the drive's buffer occupancy (hundreds of MB to ~1 GB, generation-dependent). | I (H5) |
| S13 | LTFS: PEWS = ½ index-partition size (+10 MB "not to miss PEW"); treats PEW as an **advisory** "flush the index now", EW as "no space". No PEW firmware bugs found in public release notes. | C |

## 2. Your assumptions, checked against the code

| # | Assumption | Verdict |
|---|---|---|
| A1 | TapeDrive should detect PEW support — not from "LTO-5+" alone; some LTO-4 firmware offers it. | **Correct, and the code does the opposite today**: `SetProgrammableEarlyWarningSize` hard-gates on `IsLto5Plus` (F3); the MODE SENSE is PC=00b only, so it cannot probe. Detection: S9 (§6.1). |
| A2 | With PEW, the logical-EW reserve is simplified and ruggedized by employing PEW **instead of** the byte counting. | **Half right — the key correction of this design.** PEW sits *before* EW (S1). Our TOC reserve (16 MiB … ~1 GB) is far smaller than the runway (LTO-4 31.8 GB = 3.76 %, LTO-6 110 GB = 4.34 %), so today's trip lies **past EW**, inside the runway. A PEW trip can only stop content before EW, throwing the whole runway away (~4 % of every cartridge). PEW therefore cannot replace the post-EW byte count. What it *can* replace is the **imprecise** part — the pre-EW `ReportedRemaining` curve — by extending the byte count backwards from a PEW landmark (§5.1). That is the simplification you were after; the byte count stays. |
| A3 | Changes to the rest of the stack are minimal to none (besides virtual emulation and tests). | **Correct above the drive layer** (agents, navigator, packer, services untouched; only a policy setting surfaces, §5.4). **Below it, more than "none":** the backend contract gains a PEW API, `WriteFilemarks`/`WriteSetmarks` gain a `pew` flag (F1), gRPC gains fields, and the calibration model gains an optional PEW record. |
| A4 | `VirtualTapeDriveBackend` gains PEW emulation, with UI in TapeWin's Open Virtual Drive. | **Correct.** The emulated EW zone already lives on the media profile (`VirtualTapeEwProfile`); PEWZ is defined relative to it (§8). |
| A5 | Tests use the emulation for PEW unit tests. | **Correct** (§10.1). Emulation also needs fault injection (missed EW, missed PEW, lag, unit) — that is what the backstop must be proven against. |
| A6 | Physical hardware tests verify our understanding. | **Correct and essential:** S3, S5–S6, S10–S12 are not settled by any source (§10.2). |

## 3. Code audit — what exists, what is wrong

| # | Where | Finding | Severity |
|---|---|---|---|
| F1 | `lto-direct.cs` `ScsiWriteTapemarksDirect` (~l.732) | Folds `IsProgrammableEarlyWarning || IsEarlyWarning` into one `earlyWarning` flag; the backend contract `WriteFilemarks(uint, out bool ew)` has no `pew`. Once PEWS is armed, a filemark crossing PEW is taken for **physical EW**: `TapeDrive.WriteFilemark` → `CapturePhysicalEarlyWarning` anchors the runway up to PEWS too early (logical EW fires early, up to 64 GB wasted), and with no reserve the caller sees a false EW. Latent today (PEWS never set). | Bug, latent |
| F2 | `Lto.cs` Get/SetProgrammableEarlyWarningSize | `uint` bytes: `pewsUnits * 1 MiB` overflows above 4095 MB; the field reaches 65535 MB ≈ 64 GiB. Must be `long`. | Bug, latent |
| F3 | `Lto.cs` SetProgrammableEarlyWarningSize | `if (!IsLto5Plus)` gate; no capability probe (A1). | Design |
| F4 | `Lto.cs` `c_pewsBytesPerUnit = 1024*1024` | Unit unverified (S3); `>>> VERIFY` comments on the offset can go — offset 6 is confirmed (S2) and the code applies it page-relative after the header and block descriptor, correctly. | Verify |
| F5 | `lto-direct.cs` header comment (~l.24–28) | Says PEW does **not** set EOM — wrong (S4). The live classification (`IsProgrammableEarlyWarning` on 00/07; `IsEarlyWarning` excludes it) is right regardless. Comment only. | Doc |
| F6 | `TapeDrive.IsProgrammableEarlyWarning` (l.346, set l.492) | Overwritten on every write, so with once-per-transition reporting (S5) it is true for exactly one write. Design-RemainingAndEw calls it sticky. Unused today. | Bug, latent |
| F7 | Design-RemainingAndEw l.858 (and l.150) | Claims the model "already reserves a nullable PEW curve (`LogicalPew → PewToSet`)". **It does not** — `TapeCalibration` has no PEW member. l.150 says `protected`; it is `internal`. | Doc |
| F8 | `TapeDriveBackend`, Remote, gRPC | No PEW capability or PEWS API at backend level; remote carries only the `pew` write flag and `IsLto5Plus`. The PEW helpers in `Lto.cs` (Get/Set PEWS, `GetEarlyWarningStatus`, `IsBeyondProgrammableEarlyWarning`) are **never called**. | Gap |
| F9 | `VirtualTapeDriveBackend.Write` | `pew` stub (`// pew: Phase 2`); filemarks report no EW signal split. | Gap |
| F10 | `TapeDrive.CapturePhysicalEarlyWarning` | **Confirmed (Phase 0), fixed (Phase 1).** The EW anchor is "where EW was first *seen* this session". Appending in a **new session** to a cartridge whose EOD is already past EW (a set that ended mid-runway, then reload/next day): the clamp lets the first write through (the calibrated tail curve still shows room), that write reports EW, the anchor lands at the append point, and the byte count credits the **whole** runway again — over-estimating by the bytes already past EW. Content can then run to hard EOM and the TOC is lost. Not caused by PEW and not fixed by it (the PEW point is behind us too); fixed in the tracker by the *uncertain-landmark* rule (§7.3). | Safety, fixed |

### 3.1 Phase 0 outcome

- **F1** — `WriteFilemarks`/`WriteSetmarks` take `(count, out bool pew, out bool ew)` across the whole stack (Win32,
  Virtual, TempVirtual, Remote, gRPC `bool pew = 4`); `ScsiWriteTapemarksDirect` reports 00/07 as `pew`, never as `ew`.
  `TapeDrive` routes a tapemark's `pew` to the PEW landmark only.
- **F2** — PEWS Get/Set in `long` bytes. **F3** — `ProbeProgrammableEarlyWarningSupport()` (MODE SENSE, page control
  = changeable, PEWS mask ≠ 0), cached per drive and reset in `LtoClose`; the setter is gated on the probe, not on
  `IsLto5Plus`. **F4/F5** — comments corrected. **F6** — PEW is a sticky landmark (`EarlyWarningTracker.Pew`).
  **F7** — Design-RemainingAndEw corrected.
- **F10** — `AppendIntoEwZoneTests` on an over-reporting virtual profile (64 MiB, 4 MiB runway): EOD inside the
  logical reserve but before physical EW (both a reserve-immediate and a later-crossing case) was already safe. EOD
  **past** physical EW was not: with 0.25 MiB of the 4 MiB runway left, the append ran to hard EOM (the first write
  re-anchored the whole runway; estimate 4 MiB vs true 2.36 MiB after one write). Green after Phase 1.
- F1/F6 are latent until PEWS is armed (Phase 2) — their regressions are covered at tracker level now
  (`EarlyWarningTrackerTests.Pew_*`) and at backend level by `VirtualPewEmulationTests` later.

## 4. The open points

### 4.1 PEW resolution, accuracy, safety margin

- **Resolution:** 1 PEWS unit = 1 MB of *native* capacity; range 0 … 65535 (≈ 64 GiB). Our setter rounds up — correct.
- **Unit uncertainty (S3):** 4.86 % between 10⁶ and 2²⁰. PW-3 makes it harmless by using 10⁶ both ways: units → bytes
  then never over-states the zone, and bytes → units (rounded **up**) never programs one smaller than asked. Once H4 (or a
  calibration, §9) has measured the unit for a drive profile, the measured value replaces the default.
- **Native vs host bytes:** PEWS counts tape, our counters count host bytes. With hardware compression on (a per-set
  option, `TapeFileBackupAgent` l.344) host bytes per native MB are ≥ 1 — the lower bound stays 1:1, so PW-3 holds. With
  compression off they are 1:1 by construction (same as the calibrated runway, Design-RemainingAndEw l.177).
- **Report lag (S12):** a crossing is reported only when a later command completes — up to one drive buffer of host data
  after the physical crossing. This is **not new**: the EW anchor has the same lag, and the calibrator measures the
  runway through the same path, so the bias cancels in streaming. For PEW the lag matters only where a PEW landmark
  stands in for EW: the PEW byte count subtracts a `PewLagAllowance` (default 1 GiB, to be replaced by H5's measurement).
- **Safety margin — how much, now that the TOC estimate is tight (TR-8)?** It depends on what PEW is used for:

| Use (§5) | What a PEW error costs | Margin |
|---|---|---|
| Guard landmark (default) | PEW only *starts* the byte count; EW re-anchors it with today's precision | none on the trip; `PewLagAllowance` on the PEW→EW leg |
| Reserve beyond the runway | trip at PEW: an early PEW wastes, a late PEW eats the reserve | `PewLagAllowance` + PW-3 rounding |
| Stop before EW (option) | a late PEW spills TOC copy 2 past EW — **into the runway**, which is still writable (≥ 3 %) | effectively none needed; LTFS-style 10 MB + `PewLagAllowance` for cleanliness |

  The tight TOC estimate (TR-8) is therefore not endangered: in the default use PEW never decides the trip on its own.

### 4.2 PEW vs EW — and how reliable is EW?

**EW reliability.** EW is the oldest, spec-mandated end-of-tape signal, reported on every write in the zone. Our
calibrations captured it on every run (Design-RemainingAndEw Part 7.1, LTO-3/4/6); no missed EW has been observed. The
weak points are elsewhere:

1. **The runway, not the signal.** `EwToEomDistance` is per profile, not per cartridge; worn or different-lot media and
   unmeasured generations (LTO-5/7/8/9 run on the a-priori 3 %) carry the real uncertainty. PEW cannot measure the
   runway — it lies after EW.
2. **The anchor, not the signal** — F10 (a landmark first seen mid-zone).
3. **The transport:** the SPTD path occasionally faults near EOM (`TapeCalibrator` l.704 "eom-inferred"). A lost sense
   on a faulted command is conceivable.

**Recommendation: keep EW as the authoritative tail landmark; use PEW as an earlier, independent second landmark** — it
starts the byte count early (§5.1) and arms a cheap watchdog for a missed EW (§5.2). Registering only PEW and ignoring EW
would forfeit the runway (A2) for no gain in reliability.

### 4.3 Calibration on PEW drives — still needed?

**Yes, unchanged in purpose:** the runway is what we exploit, PEW does not measure it, and only a write to hard EOM does.
Calibration *gains* a PEW measurement for free (§9): with PEWS programmed to its maximum, the run records where PEW
fired, so `host bytes PEW→EW ÷ PEWS` yields the **unit** (S3), the **lag** (S12), and whether PEW was reported once
(S5) — per drive profile. That answers 4.1 empirically and validates PEW before we lean on it.

### 4.4 User choice

PEW-vs-EW is not a reliability choice the user can make better than we can, so **no "use PEW" toggle in the normal UI**.
What *is* a genuine trade-off is capacity vs independence from the runway figure:

| Policy | Trip | Depends on | Capacity cost |
|---|---|---|---|
| **Runway** (default, = today) | past EW, byte-counted | runway (calibrated or a-priori) | none (a-priori: ~1 % below measured) |
| **Stop before EW** (opt-in) | at PEW (PEWS = reserve + margin) | nothing but PEW itself | the runway, ~3.8–4.3 % per cartridge |

Offer `EarlyWarningPolicy { Auto, Runway, StopBeforeEarlyWarning }` as an **advanced** option (TapeWin Options, `tapecon
--ew-policy`), plus a diagnostic `AllowProgrammableEarlyWarning` (default on) to sidestep a misbehaving firmware. `Auto` =
`Runway` today; §12 D-2 records when it should prefer the other.

## 5. Design — what PEW is used for

### 5.1 The guard landmark: byte counting from PEW (default on PEW drives)

At set start, program **PEWS = G** (the *guard*), reserve-independent:

```text
G = clamp(max(4 GiB, 0.5 % × capacity) , ≤ 65535 units)        // LTO-5: 7.5 GB; LTO-9: 64 GiB (clamped)
```

Then the three regimes become:

| Regime | Today | With the guard |
|---|---|---|
| before PEW | curve, polled | **no decision possible** — provably `remaining ≥ G_low + runway > reserve`, so no `ReportedRemaining` poll for EW |
| PEW → EW | curve, polled | `G_low + runway − bytesSincePew`, where `G_low = G × 10⁶ − PewLagAllowance` |
| after EW | `runway − bytesSinceEw` | unchanged |

On a PEW drive the curve leaves the EW **decision** entirely (it still serves the UI's remaining figure). Skipping it
before PEW is safe when `reserve ≤ runway_low` — the normal case by two orders of magnitude: even a missed PEW then leaves
EW to decide, exactly as today. A larger reserve is §5.3.

### 5.2 The EW watchdog (backstop for a missed EW)

After PEW the tracker polls READ POSITION (S7; no tape motion, ~ms) every `EwWatchdogInterval` (256 MiB) until EW is
seen. If **EOP = 1 without an EW sense**, EW was missed: anchor EW at the **last poll that read EOP = 0** (the earliest
it can have happened ⇒ more bytes past EW ⇒ less remaining ⇒ safe), log a warning, and record a session anomaly. If EW is
sensed without a prior PEW while PEWS is armed, PEW is distrusted for the rest of the session (the strategy falls back to
§5.1's "today" column).

The watchdog is compression-proof (it asks the drive where it is instead of predicting host bytes) and costs ~30 polls
over a typical guard. Without PEW it would have to run over the whole tape — PEW is what makes it cheap.

### 5.3 Reserves beyond the runway

If `reserve > runway_low` (a huge TOC, or a caller using `SetEarlyWarning` for something else), program
`PEWS = max(G, reserve − runway_low + PewLagAllowance)` and trip at `PEW byte count ≤ reserve` — a byte count where today
there is the curve. The throttled curve poll stays on as a second opinion (`min`) until PEW is seen, so a missed PEW is
no worse than today. A later raise (TR-2) re-programs PEWS only when it outgrows the programmed zone, with ×2
headroom, on the writing thread (TR-4); landmarks survive (TR-3). If H3 shows MODE SELECT is refused mid-tape, this case
keeps today's curve (PW-2).

### 5.4 Stop before EW (opt-in policy)

`PEWS = reserve + PewLagAllowance + 10 MB`; logical EW latches on PEW. TOC copies are written inside the PEWZ; a spill
past EW lands in the runway. Needs mid-tape MODE SELECT for raises (as §5.3); if H3 refuses it, the policy programs PEWS
from `PredictTocReserve` × 2 at set start and is otherwise unavailable.

### 5.5 Decision table — mechanism selection

| Backend | Calibration | Policy | Strategy (§7) | `EarlyWarningMechanism` |
|---|---|---|---|---|
| no EW (pre-LTO, LTO ≤ 3) | any | any | `CurveStrategy` (today) | Calibrated / Uncalibrated |
| EW, no PEW | measured / a-priori | any | `CurveStrategy` (today) | Calibrated / HardwareEarlyWarning |
| EW + PEW | measured / a-priori | Runway | `PewGuardStrategy` (§5.1–5.3) | Calibrated / **ProgrammableEarlyWarning** |
| EW + PEW | any | StopBeforeEw | `BeforeEwStrategy` (§5.4) | **ProgrammableEarlyWarning** |
| exact (un-emulated virtual) | ideal | any | `CurveStrategy` with the ideal curve (today) | Uncalibrated |
| no reserve armed | — | — | none — physical EW 1:1, PEWS disarmed (PW-4) | — |

## 6. Drive layer — detection and backend API

### 6.1 Detection (Win32)

At drive open, once: MODE SENSE(10) page 10h/01h **PC = 01b**; supported ⇔ the request succeeds **and** bytes 6–7 of the
changeable mask are non-zero. Cached per handle; reset on close. `IsLto5Plus` is no longer consulted for PEW (F3). A drive
answering ILLEGAL REQUEST is "not supported", silently (Trace).

**As built (ahead of Phase 2):** the probe runs from `LoadMedia` after a successful load — not at open — so the drive
answers with media in and the result is logged (Information) on every bench mount, yielding H1 data before any consumer
exists. A failed query **without** media is not cached (a not-ready drive may reject the MODE SENSE regardless of PEW).
The capability is deliberately **not** yet surfaced in `DriveCapabilities` / the backend contract / gRPC: nothing would
consume it, and the mechanism label must report what is *used*, not what is *supported* — both land together in Phase 2.

### 6.2 Backend contract (`TapeDriveBackend`)

```csharp
// --- Programmable Early Warning (SSC-4) ---  all defaults: unsupported
public virtual bool SupportsProgrammableEarlyWarning => false;
public virtual long ProgrammableEarlyWarningUnit => 1_000_000L;          // bytes per PEWS unit (PW-3; H4 may refine)
public virtual bool GetProgrammableEarlyWarningSize(out long bytes);     // false + ERROR_NOT_SUPPORTED
public virtual bool SetProgrammableEarlyWarningSize(long bytes);         // 0 = disarm; rounds up, clamps to the field
public virtual bool GetEarlyWarningPosition(out bool beyondPew, out bool beyondEw);   // READ POSITION BPEW / EOP

// widened (F1): the PEW crossing on a tapemark is reported separately from EW
public abstract bool WriteFilemarks(uint count, out bool pew, out bool ew);
public abstract bool WriteSetmarks(uint count, out bool pew, out bool ew);
```

`EarlyWarningMechanism` (backend) reports `ProgrammableEarlyWarning` when PEW is supported. `ReportEarlyWarning(bool)`
keeps gating both signals.

### 6.3 Implementations

| Backend | Work |
|---|---|
| `TapeDriveWin32Backend` (+ `.Lto.cs`, `.lto-direct.cs`) | §6.1 probe (`ModeSenseDeviceConfigExt` gains a `pageControl` parameter); Get/Set PEWS in `long` (F2); `GetEarlyWarningStatus` → `GetEarlyWarningPosition`; `ScsiWriteTapemarksDirect` splits pew/ew (F1); fix header comment (F5); drop `>>> VERIFY` on the offset (F4). |
| `RemoteTapeDriveBackend` + `TapeServiceNET/TapeDriveGrpcService` + `TapeDrive.proto` | `supports_pew` in drive info; `GetPews`/`SetPews`/`GetEarlyWarningPosition` RPCs; `pew` in the filemark/setmark responses. Additive proto fields only. |
| `TempVirtualTapeDriveBackend` | pass-through. |
| `VirtualTapeDriveBackend` | §8. |

## 7. TapeDrive — the EW engine as a component (the bonus)

Today the logical-EW engine is ~15 fields and ~12 methods spread over `TapeDrive` (l.44–75, 575–953, plus calls in
`WriteDirect`, `WriteFilemark`, `WriteSetmark`, `SetBlockSize`, `SetPosition`, `Locate`). PEW would add a second anchor,
a watchdog and a third regime to that. Instead, factor it out **first** (pure refactor, every EW test unchanged), then add
PEW as a strategy.

### 7.1 Shape

```csharp
namespace TapeLibNET.Drive.EarlyWarning;

[Flags] internal enum EwSignals : byte { None = 0, Programmable = 1, Physical = 2, EndOfMedia = 4 }

// One physical landmark on the current pass: where its signal first fired, bytes since, reposition rule.
//  Today's m_physicalEwSeen / m_ewAnchorBlock / m_ewZoneEntryBlock / m_bytesAfterPhysicalEwCarry, made reusable.
internal sealed class EwLandmark
{
	public bool IsSeen { get; }
	public bool IsUncertain { get; }                 // first seen on the first write of a pass (§7.3)
	public long EntryBlock { get; }                  // immovable; zone-membership test
	public void Capture(long block, bool firstWriteOfPass);
	public void OnReposition(long block);            // drop if moved before EntryBlock
	public void OnBlockSizeChanged(long block, uint oldBlockSize);   // freeze carry, re-anchor
	public long BytesSince(long block, uint blockSize);
	public void Reset();
}

// The policy: how landmarks + (optionally) the reported figure become an estimate, and what PEWS to program.
internal abstract class EarlyWarningStrategy(ITapeCalibration calibration)
{
	public abstract EarlyWarningMechanism Mechanism { get; }
	public virtual long ProgrammableZoneFor(long reserve) => 0L;                 // PEWS to arm (0 = none)
	public virtual bool NeedsReportedRemaining(EwLandmarks marks) => !marks.Ew.IsSeen;
	public abstract long EstimateRemaining(EwLandmarks marks, long? reported);   // reported: null if not polled
}
internal sealed class CurveStrategy(…)    : EarlyWarningStrategy  // today: curve before EW, runway count after
internal sealed class PewGuardStrategy(…) : EarlyWarningStrategy  // §5.1–5.3
internal sealed class BeforeEwStrategy(…) : EarlyWarningStrategy  // §5.4

// The state machine: reserve (+ pending raise), latch, landmarks, poll pacing, clamp headroom, watchdog.
//  Owns no I/O — TapeDrive passes in the block position and a poll delegate.
internal sealed class EarlyWarningTracker
{
	public long Reserve { get; }
	public bool IsLatched { get; }                         // → TapeDrive.IsEarlyWarning
	public EwLandmarks Landmarks { get; }                  // .Pew, .Ew
	public void Arm(long reserve, EarlyWarningStrategy? strategy);  // SetEarlyWarning
	public void Raise(long reserve);                       // any thread (TR-4)
	public bool ApplyPending(out long newPews);            // writing thread; newPews ≥ 0 ⇒ re-program
	public bool Clamp(ref int toWrite);                    // pre-write
	public bool OnWritten(int written, EwSignals signals); // post-write; returns the logical EW
	public void OnTapemark(EwSignals signals);
	public void OnReposition(long block);
	public void OnBlockSizeChanged(long block, uint oldBlockSize);
	public void Reset();                                   // (un)load, calibration
}
```

`TapeDrive` keeps its whole public surface (`SetEarlyWarning`, `RaiseEarlyWarning`, `IsEarlyWarning`,
`EarlyWarningMechanism`, `EstimateActualRemaining`, `NotifyNextContentWritePosition`, …) and delegates. It keeps the I/O:
polling `Remaining`, `GetCurrentBlock`, READ POSITION for the watchdog, programming PEWS. `SelectEarlyWarningMechanism`
shrinks to the decision table §5.5 returning a strategy.

### 7.2 Why this shape

- **One reason to change each:** landmarks know positions, strategies know the arithmetic, the tracker knows sequencing
  and threading (TR-3, TR-4), `TapeDrive` knows the device.
- **Testable without a drive:** the tracker and strategies are pure — unit tests feed signals and positions directly.
- **PEW is additive:** the second landmark is the same class as the first; the new regime is one strategy. `CurveStrategy`
  is today's code moved, which is what makes PW-2 checkable.
- **Low overhead:** no events, no allocation per write; the hot path stays a field read plus one comparison while far
  from the end.

### 7.3 The uncertain-landmark rule (F10, and PEW's S6/H7)

A landmark first sensed on the **first write of a pass** (after mount or reposition) may have been crossed earlier — we
did not see where. Such a landmark is `IsUncertain`, and the strategy combines its byte count with the curve:
`min(byteCount, curve(reported))` — on LTO-4+ the calibrated curve covers the tail (the min() rejection in
Design-RemainingAndEw 7.2.1 and `CurveStrategy` concerns collapse drives, LTO ≤ 3, where EW is not
used). A certain landmark keeps today's "trust the byte count".

**As built (deviation):** the curve is sampled **once, at capture** — `EwLandmark.RunwayCap = curve(reported)` — and
the estimate is `min(EwToEomDistance, RunwayCap) − bytesSince`, so the tail needs no further `Remaining` polls. "First
write of a pass" = no data write or tapemark since the last reset, reposition or forward move (`OnMovedAhead`).
Pessimistic, never optimistic: on collapse drives the cap is ~0 (the set ends at once), and a seek followed by a
first write that happens to cross EW exactly also counts as uncertain.

### 7.4 As built (Phase 1)

Flat namespace `TapeLibNET.Drive`; three files:

| Type | File | Role |
|---|---|---|
| `EwLandmark` | `EwLandmark.cs` | `IsSeen`, `EntryBlock` (immovable), `IsUncertain`, `RunwayCap`; `Capture(block, uncertain, runwayCap)` (first wins), `OnReposition(block)` (drops only before the entry), `OnBlockSizeChanging(block, oldBlockSize)`, `BytesSince`, `Reset` |
| `EarlyWarningEnvironment`, `EarlyWarningStrategy`, `CurveStrategy` | `EarlyWarningStrategy.cs` | The environment snapshot and the §5.5 table as a pure `Select(in env, out mechanism)` (moved from `TapeDrive.SelectEarlyWarningMechanism`); `EstimateRemaining(ew, bytesSinceEw, reported)`, `NeedsReportedRemaining(ew)`, `UncertainRunwayCap(reported)` |
| `IEarlyWarningHost`, `EarlyWarningTracker` | `EarlyWarningTracker.cs` | The host interface (`CurrentBlock`, `BlockSize`, `Capacity`, `ReportedRemaining`, `LogPrefix`) implemented explicitly by `TapeDrive`; the tracker owns reserve + pending raise, latch, `Ew`/`Pew` landmarks, poll pacing, clamp, TOC plan, write-position notification |

Differences from §7.1: signals are passed as `(pew, physicalEw)` booleans instead of `EwSignals`; the PEW landmark
is a property beside `Ew`, not an `EwLandmarks` pair; `Arm` takes only the reserve (`SetStrategy` is separate, since
the strategy changes on (un)load, the reserve per set); events are named for the tape event (`OnDataWritten`,
`OnTapemarksWritten`, `OnRepositioned`, `OnMovedAhead`, `OnEodMoved`, `OnNothingFits`, `OnBlockSizeChanging`). No
PEW strategy, watchdog or PEWS programming yet — the `Pew` landmark is tracked and unused (Phase 3).

One deliberate behavior change: the PEW landmark survives a backward reposition **within** its zone (the old flag
cleared on any backward move), matching the drive's report-once semantics (S5).

## 8. Virtual PEW emulation

### 8.1 Model

- `VirtualTapeEwProfile` (cartridge property) gains `bool SupportsProgrammableEarlyWarning` (drive firmware is emulated
  per profile, like the EW zone itself), `long PewsUnitBytes = 1_000_000`, and `long PewTripOffset = 0` (signed bytes:
  < 0 trips early, > 0 late — emulates inaccuracy and lag).
- `VirtualTapeDriveBackend` holds PEWS (mode-page state: per drive, volatile, cleared on close) and implements §6.2.
- `VirtualTapeMedia` computes the PEWZ start: `capacity − EarlyWarningZone − PEWS × PewsUnitBytes + PewTripOffset`,
  head-position based like `IsInEarlyWarningZone`.
- **Reporting:** edge-triggered once per transition (S5); a reposition before the PEWZ re-arms it; a PEWS change that puts
  the head inside the new zone reports on the next write (S6 as mhvtl — tests pin this choice, H7 may revise). Both
  `WriteBlocks` and `WriteMark` report it; the filemark path reports pew and ew separately (F1).
- `GetEarlyWarningPosition`: BPEW = in PEWZ or past EW (0 if PEWS = 0); EOP = in the EW zone.
- **Fault injection** (tests only, `internal`): `DropPhysicalEwReports`, `DropPewReports` — what §5.2 must survive.

### 8.2 TapeWin — Open Virtual Drive

In *Emulate End-of-Media Behavior* (`OpenVirtualDriveWindow.xaml` l.367+, `OpenVirtualDriveViewModel` `BuildProfile`):

| Control | Binding | Enabled when |
|---|---|---|
| ☐ *Programmable early warning (PEW)* | `EmulatePew` | EW zone > 0 |
| *PEW trip offset* (value + unit, signed) | `PewTripOffsetValue/Unit` | PEW checked |
| *PEWS unit* (10⁶ B / 2²⁰ B) | `PewsUnit` | PEW checked |

Tooltips per the existing style ("Distance … Real, writable medium."). Persisted with the other virtual-drive settings.
`tapecon` has no EW emulation flags today; none added.

## 9. Calibration

- **Model:** `TapeCalibration` gains `ProgrammableEarlyWarningPoint? Pew` — `(int PewsUnits, long HostBytesPewToEw,
  bool ReportedOnce)`; additive and nullable in the stored format, absent on old profiles. F7's phantom
  "`LogicalPew → PewToSet` curve" is **not** introduced: PEW is a landmark, not a curve.
- **Calibrator:** on PEW drives, `RunGuard` programs `PEWS = max` (≈ 64 GiB before EW — long enough that the 4.86 % unit
  gap dwarfs the lag) and restores it after; `CalibrateLoop` captures the first PEW like the EW point; the result logs the derived unit
  (`HostBytesPewToEw / PewsUnits`) and lag. Recalibration compares it.
- **Consumption:** `ProgrammableEarlyWarningUnit` and `PewLagAllowance` come from the matched calibration when present,
  else the defaults (PW-3).
- **UI:** the calibration view shows "PEW: unit …, lag …" when present.

## 10. Tests

### 10.1 Unit tests (virtual; `TapeLibNET.Tests`)

| Suite | Proves |
|---|---|
| `VirtualPewEmulationTests` | not supported without the flag (Set → false, NOT_SUPPORTED); round-trip with rounding up; PEW once per transition; re-report after reposition before the PEWZ; level trigger on PEWS change inside the zone; filemark/setmark crossing reports `pew`, not `ew`; BPEW/EOP; PEWS 0 ⇒ never; cleared on close |
| `EwLandmarkTests`, `EarlyWarningStrategyTests`, `EarlyWarningTrackerTests` (pure, **done**) | landmark capture/carry/reposition/reset; the §5.5 selection table; `CurveStrategy` before EW, after a certain and an uncertain landmark; tracker 1:1 surfacing, exact reserve on an honest curve, poll throttling, raise semantics (TR-2..TR-4), clamp/plan, landmark certainty, reposition, write-position notification, PEW landmark — against a fake `IEarlyWarningHost` |
| `PewGuardTests` | no `ReportedRemaining` poll before PEW (counting backend wrapper); byte count PEW→EW; EW re-anchors; reserve > runway ⇒ PEWS raised, trip at PEW; raise re-programs with ×2 headroom and keeps landmarks (TR-3); `PewTripOffset` late/early stays within PW-1 |
| `EwWatchdogTests` | `DropPhysicalEwReports` ⇒ EW synthesized at the last EOP = 0 poll, warning logged, TOC still fits; `DropPewReports` ⇒ PEW distrusted, falls back to today |
| `BeforeEwPolicyTests` | trip at PEW; both TOC copies before EW; spill into the runway still restores |
| `PewHygieneTests` | PEWS armed only with a reserve; 0 on reserve 0, unload, close; never on TOC-in-partition |
| `TapemarkPewRegressionTests` | F1: a filemark crossing PEW neither anchors EW nor surfaces EW |
| `AppendIntoEwZoneTests` (**done**) | F10: EOD inside the reserve before physical EW, and past physical EW (several runway leftovers) → append ⇒ the reserve is preserved; the estimate after the first append write is not the full runway |
| Existing | `CalibrationAndLogicalEwTests` (l.509 then asserts the sticky PEW flag false after reload), `VirtualDriveEarlyWarningTests` (the "Phase 2 stub" asserts become PEW-off asserts), `LogicalEwReserveRaiseTests`, the multivolume suites — all unchanged in outcome |
| End-to-end | a multivolume backup/restore on a PEW profile: every file restores, both TOC copies stand, `EarlyWarningMechanism = ProgrammableEarlyWarning` |

### 10.2 Physical tests (`TapeLibNET.Tests/Physical/PhysicalPewTests.cs`)

`[Collection(PhysicalDriveCollectionDefinition.Name)]`, `[Trait("Category", "Physical")]`, ordered. Destructive ones
(H4–H7, H11, H12) need the long-run opt-in the calibration tests use. Each logs its figures — they feed §12.

| # | Question | Method |
|---|---|---|
| H1 | Is PEW supported? | changeable mask; expected true on LTO-5+, maybe on LTO-4 (firmware), false on LTO-3/DAT/AIT |
| H2 | Does PEWS round-trip, and what survives? | set/get; across load/unload, rewind, close/open, bus reset |
| H3 | Is MODE SELECT accepted mid-tape, and what does it cost? | set PEWS at BOP, mid-tape and while streaming; time it; does it flush? |
| H4 | The unit | PEWS = 65535, compression off: host bytes PEW→EW ≈ 65.5 GB (10⁶) or 68.7 GB (2²⁰) — the 4.86 % gap dwarfs the lag |
| H5 | Lag and jitter | H4 repeated ×3; compression on vs off; PEW vs READ POSITION BPEW at the same moment |
| H6 | Once or every write? Filemarks? | count PEW senses across the PEWZ; cross on a filemark and a setmark |
| H7 | Re-entry and level trigger | locate back before the PEWZ and re-cross; raise PEWS so the head is inside; mount with EOD inside the PEWZ |
| H8 | READ POSITION truth | BPEW/EOP before/after each sense |
| H9 | Partitions | PEWS on a partitioned cartridge: does the PEWZ apply on both partitions? |
| H10 | Side effects | PEWS armed: do any non-SPTD paths (`WriteFile`, `WriteTapemark`, format, partition switch) fail or misreport? |
| H11 | EW reliability and runway | EW sense on every write in the zone; runway on ≥ 2 cartridges per generation — firms up the a-priori 3 % for LTO-5+ |
| H12 | F10 on hardware | end a set mid-runway, reload, append; does EW appear on the first write; what does the tail curve say? |

## 11. Implementation plan

| Phase | Content | Acceptance |
|---|---|---|
| **0 — Groundwork** ✔ | `AppendIntoEwZoneTests` (confirm F10 red); F1 contract widening (`WriteFilemarks`/`WriteSetmarks` + all backends, gRPC); F2 `long`; F5 comment; F6 sticky PEW flag; F7 doc corrections | build green; F1/F6 regression tests; F10 confirmed or refuted (if refuted, §7.3 shrinks to PEW's H7 case) — **done, F10 confirmed (§3.1)** |
| **1 — Extract the EW engine** ✔ | `EwLandmark`, `EarlyWarningTracker`, `CurveStrategy`; `TapeDrive` delegates; §7.3 uncertain-landmark rule (fixes F10) | every existing EW / reserve / multivolume test passes unchanged; `EarlyWarningTrackerTests`; F10 green — **done (§7.4)** |
| **2 — Backend PEW API** | §6: contract, Win32 probe + Get/Set + READ POSITION, Remote/gRPC, TempVirtual, virtual emulation §8.1 | `VirtualPewEmulationTests`; Win32 compiles against the contract; H1–H3 run on the bench |
| **3 — PEW in TapeDrive** | `PewGuardStrategy` (§5.1, §5.3), watchdog (§5.2), hygiene (PW-4), mechanism label; `BeforeEwStrategy` + `EarlyWarningPolicy` | `PewGuardTests`, `EwWatchdogTests`, `BeforeEwPolicyTests`, `PewHygieneTests`, end-to-end |
| **4 — Calibration** | §9 model + calibrator + consumption | virtual calibration on a PEW profile records the unit and `PewTripOffset`; old profiles load |
| **5 — UI and settings** | §8.2 Open Virtual Drive; `EarlyWarningPolicy` and `AllowProgrammableEarlyWarning` in TapeWin Options (advanced) and `tapecon --ew-policy`; drive info "Programmable early warning: supported/armed" | manual check; help pages updated (Design-Help) |
| **6 — Hardware** | `PhysicalPewTests` H4–H12; adjust defaults (unit, `PewLagAllowance`, G, a-priori runway) from the results | results table appended here as §13; defaults justified by measurement |
| **7 — Docs** | Design-RemainingAndEw "Deferred — Phase 2" → pointer to this doc; Context Primer EW section | — |

Phases 0–1 are valuable without PEW (F1, F10, structure) and can ship alone.

## 12. Open decisions

| # | Question | Recommendation |
|---|---|---|
| D-1 | Guard size G | `max(4 GiB, 0.5 % capacity)`, clamped — revisit after H5 (must be ≫ lag) |
| D-2 | Should `Auto` choose *Stop before EW* on PEW drives with only an a-priori runway (LTO-5/7/8/9 never measured)? | Not now (costs ~4 % on every uncalibrated cartridge). Revisit after H11: if any generation's runway is < the a-priori 3 %, either lower the a-priori or switch `Auto` for that generation |
| D-3 | User-facing policy | advanced only: `EarlyWarningPolicy` + `AllowProgrammableEarlyWarning`; no PEW toggle in the main UI |
| D-4 | Watchdog polling interval | 256 MiB after PEW; confirm READ POSITION cost under streaming in H3/H8 |
| D-5 | PEWS on IBM drives: save (SP=1) as LTFS does? | No — PW-4; volatile is what we want |
