using Microsoft.Extensions.Logging;

namespace TapeLibNET.Drive;

/// <summary>
/// What the <see cref="EarlyWarningTracker"/> needs from the drive: positions and the reported remaining. Each member
///  may query the device, so the tracker reads them only when needed.
/// </summary>
internal interface IEarlyWarningHost
{
    /// <summary>The drive's authoritative logical block position.</summary>
    long CurrentBlock { get; }

    /// <summary>The current block size, in bytes.</summary>
    uint BlockSize { get; }

    /// <summary>The capacity of the current partition, in bytes.</summary>
    long Capacity { get; }

    /// <summary>The drive's RAW reported remaining on the content partition, in bytes.</summary>
    long ReportedRemaining { get; }

    /// <summary>The prefix for log messages.</summary>
    string LogPrefix { get; }
}

/// <summary>
/// The logical early-warning engine (Design-Pew §7; mechanism in Design-RemainingAndEw, reserve in Design-TocReserve):
///  maps the backend's early-warning signals and reported remaining — through the selected
///  <see cref="EarlyWarningStrategy"/> — onto the caller's reserve. Owns the sequencing and threading: the reserve and
///  its pending raise, the sticky latch, the landmarks, the poll pacing, the pre-write clamp. Owns no I/O — the drive
///  (<see cref="IEarlyWarningHost"/>) supplies positions and the reported remaining.
/// </summary>
/// <remarks>
/// Threading: <see cref="Reserve"/> may be read and <see cref="Raise"/> called from any thread; everything else runs on
///  the thread that drives the tape.
/// </remarks>
internal sealed class EarlyWarningTracker(IEarlyWarningHost host, ILogger logger)
{
    #region *** Private Fields ***

    // Desired LOGICAL early-warning reserve, in bytes before EOM (0 = none). Preserved across media reload (a session
    //  preference like block size); cleared only by Disarm.
    private long m_reserve = 0L;

    // A reserve raise requested for the running set (Design-TocReserve TR-2..TR-4): written by any thread (Raise),
    //  consumed by the writing thread at the start of a write (ApplyPending). -1 = none pending.
    private long m_pending = -1L;

    // A write of the current pass (since the last reset or reposition) has already completed: a landmark sensed from
    //  now on was crossed by the write that senses it, so it is certain (Design-Pew §7.3).
    private bool m_passHasWritten = false;

    private long m_bytesSinceRemainingPoll = 0L;    // paces the ReportedRemaining poll (approx ok)
    // Writable headroom (estimate minus reserve) observed at the last poll. Paces the NEXT poll so the sampling rate
    //  tracks how little is actually left. long.MaxValue = not yet polled (first write after a reserve is set polls
    //  immediately to establish a real value).
    private long m_writableHeadroomAtLastPoll = long.MaxValue;

    // TEMPORARY write-position notification, see NotifyWritePosition. -1 = none.
    private long m_notifiedApproxWrittenBytes = -1L;

    #endregion // *** Private Fields ***

    #region *** Constants ***

    // Upper bound for the (device-querying) ReportedRemaining poll used by the pre-physical-EW logical EW check. The
    //  effective interval is scaled down from this ceiling to a fraction of the WRITABLE headroom still ahead of the
    //  reserve (see RemainingPollInterval), so the check also works on drives WITHOUT a physical EW and on media whose
    //  headroom is smaller than the ceiling -- there the curve poll is the ONLY way logical EW can fire.
    internal const long RemainingPollIntervalMax = 64L * 1024 * 1024; // 64 MB

    // The fraction of the cached headroom a poll interval (and a write the clamp lets through unchecked) may span:
    //  sampling every quarter of the headroom bounds the overshoot to ~25% of it, at a cost of at most 4 queries per
    //  headroom-width of tape.
    private const long c_headroomFraction = 4L;

    #endregion // *** Constants ***

    #region *** State ***

    /// <summary>
    /// The logical early-warning reserve, in bytes before physical EOM (0 = none).
    /// </summary>
    /// <remarks>Read from any thread: the writing thread updates it when it applies a raise.</remarks>
    public long Reserve => Volatile.Read(ref m_reserve);

    /// <summary>The sticky logical early warning: the last write crossed the reserve (→ <see cref="TapeDrive.IsEarlyWarning"/>).</summary>
    public bool IsLatched { get; private set; }

    /// <summary>The built-in (physical) early-warning landmark: the anchor of the precise tail estimate.</summary>
    public EwLandmark Ew { get; } = new();

    /// <summary>The programmable-early-warning landmark. Reserved for a PEW strategy (Design-Pew §5); tracked, not yet used
    ///  by any estimate.</summary>
    public EwLandmark Pew { get; } = new();

    /// <summary>The selected strategy; <see langword="null"/>: surface the backend's physical early warning 1:1.</summary>
    public EarlyWarningStrategy? Strategy { get; private set; }

    /// <summary>How the logical early warning is currently realized.</summary>
    public EarlyWarningMechanism Mechanism { get; private set; } = EarlyWarningMechanism.None;

    /// <summary>A temporary write-position notification is in force (see <see cref="NotifyWritePosition"/>).</summary>
    public bool HasWritePositionNotification => m_notifiedApproxWrittenBytes >= 0L;

    // The poll must be fine-grained relative to the headroom it is watching shrink -- NOT relative to the reserve,
    //  which may be arbitrarily large compared to what is actually left (e.g. a 32 MiB TOC reserve on a 36 MiB
    //  cartridge leaves ~2 MiB of headroom). Floored at the block size so it can never degenerate to polling on every
    //  write. Uses the headroom CACHED at the last poll, so this stays a pure arithmetic property: it is read on every
    //  write and must never query the device itself.
    private long RemainingPollInterval
    {
        get
        {
            // Guard the (pathological) case of a block size at/above the ceiling, which would make min > max and
            //  throw in Math.Clamp.
            long floor = Math.Clamp(Math.Max(1L, host.BlockSize), 1L, RemainingPollIntervalMax);
            return Math.Clamp(Math.Max(0L, m_writableHeadroomAtLastPoll) / c_headroomFraction, floor, RemainingPollIntervalMax);
        }
    }

    #endregion // *** State ***

    #region *** Configuration ***

    /// <summary>Resets the per-pass runtime state. Called on (un)load, format, close, and by the calibrator.</summary>
    /// <remarks>Keeps the reserve (a session preference) and the strategy; drops a pending raise, which never outlives
    ///  the medium or the run.</remarks>
    public void Reset()
    {
        IsLatched = false;
        Ew.Reset();
        Pew.Reset();
        m_passHasWritten = false;
        m_bytesSinceRemainingPoll = 0L;
        m_writableHeadroomAtLastPoll = long.MaxValue;
        Interlocked.Exchange(ref m_pending, -1L);
    }

    /// <summary>Selects the strategy and the precision label (see <see cref="EarlyWarningStrategy.Select"/>).</summary>
    public void SetStrategy(EarlyWarningStrategy? strategy, EarlyWarningMechanism mechanism)
    {
        Strategy = strategy;
        Mechanism = mechanism;
    }

    /// <summary>Arms <paramref name="reserve"/> bytes for a new set (0 = none). Drops any raise still pending from the
    ///  previous set: a raise belongs to the set it was made for.</summary>
    public void Arm(long reserve)
    {
        Interlocked.Exchange(ref m_pending, -1L);
        Volatile.Write(ref m_reserve, Math.Max(0L, reserve));
    }

    /// <summary>Clears the reserve (drive closed).</summary>
    public void Disarm() => Arm(0L);

    /// <summary>
    /// Requests the reserve be raised to <paramref name="reserve"/> — never lowered (Design-TocReserve TR-2). Safe from any
    ///  thread; applied by <see cref="ApplyPending"/> on the writing thread (TR-4). Several raises before it collapse into
    ///  the largest.
    /// </summary>
    public void Raise(long reserve)
    {
        long pending;
        do
        {
            pending = Volatile.Read(ref m_pending);
            if (reserve <= pending)
                return;
        }
        while (Interlocked.CompareExchange(ref m_pending, reserve, pending) != pending);
    }

    /// <summary>
    /// Applies a pending <see cref="Raise"/> — first thing in a write, on the writing thread. Ignored without an armed
    ///  reserve: a raise never arms one. Keeps every runtime state — landmarks, byte count, latch (TR-3).
    /// </summary>
    /// <remarks>
    /// Invalidates the cached headroom rather than shifting it: the cache may be up to one poll interval stale, and a
    ///  stale value less a large raise could still let the clamp skip a write that crosses the new reserve. Invalidated,
    ///  the clamp takes one fresh estimate on this very write, and the throttled poll runs on it too.
    /// </remarks>
    /// <returns><see langword="true"/> when the reserve was raised.</returns>
    public bool ApplyPending()
    {
        if (Volatile.Read(ref m_pending) < 0L)
            return false;                                   // the common case: one read, nothing pending
        long pending = Interlocked.Exchange(ref m_pending, -1L);
        long reserve = m_reserve;                           // written only on this thread
        if (reserve <= 0L || pending <= reserve)
            return false;                                   // never arms a reserve; never lowers one (TR-2)

        Volatile.Write(ref m_reserve, pending);
        m_writableHeadroomAtLastPoll = long.MaxValue;       // the clamp re-estimates on this write
        m_bytesSinceRemainingPoll = long.MaxValue / 2;      // ...and so does the throttled pre-EW poll
        logger.LogTrace("{Prefix}: Early-warning reserve raised from {Old} B to {New} B", host.LogPrefix, reserve, pending);
        return true;
    }

    /// <summary>
    /// TEMPORARY write-position notification, used ONLY for the special "repositioned but not yet written" case (e.g.
    ///  overwriting an earlier backup set). The drive's remaining is capacity − EOD, stale after a backward seek, so an
    ///  overwrite would trip a premature logical early warning and clamp every write to zero. While in force, the EW
    ///  DECISIONS use (capacity − <paramref name="approxWrittenBytes"/>) instead; the public estimate stays on the drive
    ///  figure. Cleared by the first write (<see cref="OnEodMoved"/>); pass a negative value to clear explicitly.
    /// </summary>
    public void NotifyWritePosition(long approxWrittenBytes)
        => m_notifiedApproxWrittenBytes = approxWrittenBytes >= 0L ? approxWrittenBytes : -1L;

    #endregion // *** Configuration ***

    #region *** Tape Events ***

    /// <summary>A write reset EOD: the drive's remaining is authoritative again, so the notification is no longer needed.</summary>
    public void OnEodMoved() => m_notifiedApproxWrittenBytes = -1L;

    /// <summary>
    /// Nothing fits ahead of the reserve: the write was skipped, and the logical early warning latches so the caller
    ///  wraps up the set.
    /// </summary>
    public void OnNothingFits() => IsLatched = true;

    /// <summary>
    /// Processes a data write: captures the landmarks, then maps the signals and the estimate onto the logical early
    ///  warning and latches it.
    /// </summary>
    /// <param name="written">Bytes written.</param>
    /// <param name="pew">The backend sensed the programmable early warning.</param>
    /// <param name="physicalEw">The backend sensed its built-in early warning.</param>
    /// <param name="forced">The write was clamped or trimmed: the set must end here regardless.</param>
    /// <returns>The logical early warning.</returns>
    public bool OnDataWritten(int written, bool pew, bool physicalEw, bool forced)
    {
        // We ALWAYS track the landmarks: cheap (captured once), and required by the precise tail estimate even
        //  when NO logical reserve was requested.
        CaptureSignals(pew, physicalEw, moved: written > 0);

        bool logicalEw = Evaluate(written, physicalEw) || forced;
        if (logicalEw && !IsLatched)
            logger.LogInformation("{Prefix}: WriteDirect crossed logical early-warning boundary", host.LogPrefix);
        IsLatched = logicalEw;
        return logicalEw;
    }

    /// <summary>Processes a tapemark write: captures the landmarks. The logical early warning is left to the next data write.</summary>
    public void OnTapemarksWritten(bool pew, bool physicalEw) => CaptureSignals(pew, physicalEw, moved: true);

    /// <summary>
    /// The tape moved AHEAD (forward space, seek to EOD): this pass ends, landmarks stay. A landmark sensed by the next
    ///  write may have been crossed before it (Design-Pew §7.3).
    /// </summary>
    public void OnMovedAhead() => m_passHasWritten = false;

    /// <summary>
    /// Re-evaluates after a REPOSITION to <paramref name="block"/> on the content partition (backwards, or onto the
    ///  partition), since early warning is a property of the physical position, not a permanent latch. The derived
    ///  logical latch is always dropped — it re-fires on the next write if still in the tail (e.g. a file-write retry a
    ///  few blocks back), and stays clear once the caller has repositioned out of the zone (e.g. a rewind to overwrite
    ///  earlier sets). A landmark is kept unless the tape moved before it.
    /// </summary>
    public void OnRepositioned(long block)
    {
        IsLatched = false;
        m_passHasWritten = false;
        Pew.OnReposition(block);

        if (Ew.OnReposition(block))
        {
            // Left the zone → reset the pre-EW curve-poll pacing to a clean state. (A within-zone move deliberately
            //  KEEPS the cached headroom so the clamp stays armed for the very next write, and keeps the poll counter
            //  high so that write re-polls immediately.)
            m_bytesSinceRemainingPoll = 0L;
            m_writableHeadroomAtLastPoll = long.MaxValue;
        }
    }

    /// <summary>The block size is about to change from <paramref name="oldBlockSize"/>: freezes the byte counts.</summary>
    public void OnBlockSizeChanging(uint oldBlockSize)
    {
        if (!Ew.IsSeen && !Pew.IsSeen)
            return;                                         // no landmark: spare the position query
        long block = host.CurrentBlock;
        Ew.OnBlockSizeChanging(block, oldBlockSize);
        Pew.OnBlockSizeChanging(block, oldBlockSize);
    }

    #endregion // *** Tape Events ***

    #region *** Estimates ***

    /// <summary>
    /// Physical-tape bytes written since the built-in early warning fired, measured from the drive's authoritative block
    ///  position and carried across block-size changes. 0 before physical EW.
    /// </summary>
    public long BytesAfterPhysicalEw() => Ew.IsSeen ? Ew.BytesSince(host.CurrentBlock, host.BlockSize) : 0L;

    /// <summary>
    /// Best available estimate of the bytes still actually writable — the strategy applied to the drive's reported
    ///  remaining; without a strategy, the raw reported remaining.
    /// </summary>
    public long EstimateRemaining()
    {
        long reported = host.ReportedRemaining;
        if (reported < 0L)
            return 0L;

        return Strategy is null ? reported : Strategy.EstimateRemaining(Ew, BytesAfterPhysicalEw(), reported);
    }

    // Actual-remaining estimate for EW DECISIONS only. Identical to EstimateRemaining() in steady state, but while the
    //  write-position notification is in force it substitutes (Capacity − approxWrittenBytes) — a proxy for the
    //  driver's reported (capacity − EOD) once writing resumes — for the stale drive figure.
    private long EstimateRemainingForEw()
    {
        if (!HasWritePositionNotification)
            return EstimateRemaining();

        long reported = Math.Max(0L, host.Capacity - m_notifiedApproxWrittenBytes);
        return Strategy is null ? reported : Strategy.EstimateRemaining(Ew, BytesAfterPhysicalEw(), reported);
    }

    #endregion // *** Estimates ***

    #region *** Write Planning ***

    /// <summary>
    /// Clamps a pending write so it cannot overrun the reserve in a single call. The logical early warning is
    ///  necessarily evaluated AFTER a write, so a write that is large relative to the reserve could otherwise consume
    ///  the reserve -- the room set aside for the TOC -- before anyone gets a chance to react.
    /// <para>
    /// Deliberately cheap and self-limiting: it only engages once the write is big enough to matter relative to the
    ///  headroom still ahead of the reserve, so on real drives -- where a 256 KiB write sits against gigabytes of
    ///  headroom -- it never fires and costs a single comparison. It becomes active exactly in the coarse-granularity
    ///  regime (tiny emulated media, a nearly-full cartridge, or a genuinely huge write) where the post-hoc signal is
    ///  too late to be useful.
    /// </para>
    /// </summary>
    /// <param name="toWrite">Block-aligned byte count to write; reduced in place if it would overrun.</param>
    /// <returns>True if the write was clamped, i.e. the reserve boundary is being reached now.</returns>
    public bool Clamp(ref int toWrite)
    {
        long reserve = m_reserve;
        if (reserve <= 0L || IsLatched)
            return false;

        // Only worth checking once a single write could eat a meaningful part of the headroom still ahead of the
        //  reserve, using the value cached by the EW poll so this stays off the hot path.
        if (m_writableHeadroomAtLastPoll != long.MaxValue
            && toWrite < m_writableHeadroomAtLastPoll / c_headroomFraction)
            return false;

        long writable = EstimateRemainingForEw() - reserve;
        m_writableHeadroomAtLastPoll = writable; // refresh the pacing hint; we just paid for the query
        if (writable >= toWrite)
            return false;

        uint blockSize = host.BlockSize;
        long aligned = writable > 0L && blockSize > 0
            ? writable - (writable % blockSize)
            : 0L;

        logger.LogInformation(
            "{Prefix}: Clamping write of {ToWrite} B to {Aligned} B to preserve the {Reserve} B early-warning reserve",
            host.LogPrefix, toWrite, aligned, reserve);

        toWrite = (int)Math.Min(aligned, toWrite);
        return true;
    }

    /// <summary>
    /// Plans a write against the reserve it will need (Design-TocReserve §4.3): writes the largest prefix of <c>b</c>
    ///  blocks with <c>b × BlockSize + reserveForBlocks(b) ≤ estimated remaining</c>, and grows the reserve to
    ///  <c>reserveForBlocks(b)</c> — never lowering it (TR-2), never arming one (no reserve → no planning).
    /// </summary>
    /// <returns><see langword="true"/> when the write was trimmed: the set must end after it.</returns>
    /// <remarks>
    /// <para>
    /// <b>Cheap path</b> — no device query — when the write plus the reserve's growth is well inside the headroom cached
    ///  at the last poll: the clamp's own rule ("actual ≥ ¾ of cached") then still leaves more than the write.
    /// </para>
    /// <para>
    /// <b>Slow path</b> — one estimate, then a descending scan: <paramref name="reserveForBlocks"/> is a monotone step
    ///  function, cheap to evaluate (a binary search and a snapshotted formula), so the scan costs no I/O.
    /// </para>
    /// </remarks>
    public bool PlanAgainstTocReserve(ref int toWrite, Func<int, long> reserveForBlocks)
    {
        long desired = m_reserve;
        if (desired <= 0L)
            return false; // no reserve armed: nothing to plan against

        int blockSize = (int)host.BlockSize;
        int blocks = toWrite / blockSize;
        long full = Math.Max(desired, reserveForBlocks(blocks));
        long growth = full - desired;

        if (!IsLatched && m_writableHeadroomAtLastPoll != long.MaxValue
            && toWrite + growth < m_writableHeadroomAtLastPoll / c_headroomFraction)
        {
            if (growth > 0L)
            {
                Volatile.Write(ref m_reserve, full);
                m_writableHeadroomAtLastPoll -= growth;
            }
            return false;
        }

        long available = EstimateRemainingForEw();
        int best = 0;
        for (int b = blocks; b > 0; b--)
        {
            if ((long)b * blockSize + Math.Max(desired, reserveForBlocks(b)) <= available)
            {
                best = b;
                break;
            }
        }

        long chosen = Math.Max(desired, reserveForBlocks(best));
        Volatile.Write(ref m_reserve, chosen);
        m_writableHeadroomAtLastPoll = available - chosen;

        if (best == blocks)
        {
            if (chosen > desired)
                logger.LogTrace("{Prefix}: TOC reserve {Old} B → {New} B for this write", host.LogPrefix, desired, chosen);
            return false;
        }
        logger.LogInformation(
            "{Prefix}: Write of {Blocks} block(s) trimmed to {Best}: the TOC of the files it starts needs a {Reserve} B reserve",
            host.LogPrefix, blocks, best, chosen);
        toWrite = best * blockSize;
        return true;
    }

    #endregion // *** Write Planning ***

    #region *** Private Helpers ***

    /// <summary>Latches the backend's early-warning signals after any write (data or tapemark).
    /// <para>The PEW landmark is STICKY like the physical one: the drive reports the PEW crossing ONCE (SSC), so the
    ///  following GOOD writes must not clear it.</para></summary>
    private void CaptureSignals(bool pew, bool physicalEw, bool moved)
    {
        if (pew && !Pew.IsSeen)
            CaptureLandmark(Pew, "Programmable early warning", withRunwayCap: false);
        if (physicalEw && !Ew.IsSeen)
            CaptureLandmark(Ew, "Physical early warning", withRunwayCap: true);
        if (moved)
            m_passHasWritten = true;
    }

    // A landmark sensed on the first write of a pass may have been crossed earlier — we did not see where — so the
    //  bytes counted from it under-count. For the built-in EW the strategy caps its runway with the curve, sampled now
    //  (one device query, once per pass).
    private void CaptureLandmark(EwLandmark mark, string what, bool withRunwayCap)
    {
        bool uncertain = !m_passHasWritten;
        long runwayCap = uncertain && withRunwayCap && Strategy is not null
            ? Strategy.UncertainRunwayCap(host.ReportedRemaining)
            : long.MaxValue;

        mark.Capture(host.CurrentBlock, uncertain, runwayCap);
        if (uncertain)
            logger.LogInformation("{Prefix}: {What} already in force at block {Block} on the first write of a pass; runway capped at {Cap} B",
                host.LogPrefix, what, mark.EntryBlock, runwayCap);
        else
            logger.LogTrace("{Prefix}: {What} at block {Block}", host.LogPrefix, what, mark.EntryBlock);
    }

    /// <summary>
    /// Maps the physical early warning and the estimate onto the reserve. With no reserve requested or no strategy it
    ///  surfaces the physical EW 1:1 — which is exactly what a calibration RUN sees, since the calibrator loads no
    ///  calibration.
    /// </summary>
    private bool Evaluate(int written, bool physicalEw)
    {
        // No reserve requested → surface the drive's physical EW 1:1 (legacy; and exactly what a calibration RUN needs
        //  to capture the landmark). Sticky so the once-seen landmark never flickers. Likewise without a strategy.
        long reserve = m_reserve;
        if (reserve <= 0L || Strategy is null)
            return IsLatched || physicalEw;

        // Throttle the costly device-remaining poll of the pre-physical-EW curve regime. We skip it ONLY while EW is
        //  NOT currently latched (and no cheap fresh estimate is available): preserving the un-latched state avoids a
        //  device query on every write far from EOM. We deliberately do NOT skip while EW IS latched — a fresh estimate
        //  is then worth it, so a reposition/overwrite that genuinely freed room can CLEAR the latch on the next
        //  accepted write instead of it lingering (the overwrite bug). With a write-position notification or once the
        //  estimate needs no device poll, we always evaluate.
        if (!IsLatched && !HasWritePositionNotification && Strategy.NeedsReportedRemaining(Ew))
        {
            m_bytesSinceRemainingPoll += written;
            if (m_bytesSinceRemainingPoll < RemainingPollInterval)
                return false; // not latched, between polls (physicalEw necessarily false here) ⇒ no EW yet
            m_bytesSinceRemainingPoll = 0L;
        }

        // A fresh estimate DEFINITIVELY sets the logical EW: fires when ≤ the reserve, and CLEARS a previously-latched
        //  EW when there is room again. Also paces the next poll / arms the clamp.
        long est = EstimateRemainingForEw();
        m_writableHeadroomAtLastPoll = est - reserve;
        return est <= reserve;
        // Do NOT "|| physicalEw": in the pre-EW regime physicalEw is provably false (see above); in the post-EW regime
        //  firing on it would wrongly abandon the calibrated tail runway (e.g. LTO-4+'s ~30 GB).
    }

    #endregion // *** Private Helpers ***
}
