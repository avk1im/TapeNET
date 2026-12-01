using TapeLibNET.Calibration;

namespace TapeLibNET.Drive;

/// <summary>
/// What the early-warning mechanism selection depends on (Design-Pew §5.5) — a snapshot taken from the drive, so the
///  selection itself stays a pure function.
/// </summary>
/// <param name="IsMediaLoaded">Media is loaded; without it there is no mechanism.</param>
/// <param name="Measured">The matching, measured calibration, or <see langword="null"/>.</param>
/// <param name="BackendMechanism">What the backend itself offers (<see cref="TapeDriveBackend.EarlyWarningMechanism"/>).</param>
/// <param name="LtoGeneration">The drive's LTO generation: positive for LTO, 0 for pre-LTO SCSI, −1 otherwise.</param>
/// <param name="Capacity">The medium's capacity in bytes; ≤ 0 when unknown.</param>
/// <param name="ReportsExactRemaining">The backend's remaining figure is the truth (un-emulated virtual drive).</param>
/// <param name="ProfileKey">The drive+media profile key, for a synthesized calibration.</param>
internal readonly record struct EarlyWarningEnvironment(
    bool IsMediaLoaded,
    ITapeCalibration? Measured,
    EarlyWarningMechanism BackendMechanism,
    int LtoGeneration,
    long Capacity,
    bool ReportsExactRemaining,
    string ProfileKey);

/// <summary>
/// The arithmetic of the logical early warning (Design-Pew §7.1): how the landmarks and the drive's reported remaining
///  become an estimate of the bytes still actually writable. Stateless — the per-pass state lives in the
///  <see cref="EarlyWarningTracker"/> and its <see cref="EwLandmark"/>s.
/// </summary>
/// <param name="calibration">The calibration driving the estimate: measured, a-priori, or ideal.</param>
/// <param name="mechanism">The precision label reported for the estimate.</param>
internal abstract class EarlyWarningStrategy(ITapeCalibration calibration, EarlyWarningMechanism mechanism)
{
    /// <summary>The calibration driving the estimate.</summary>
    public ITapeCalibration Calibration { get; } = calibration;

    /// <summary>How the logical early warning is realized with this strategy.</summary>
    public EarlyWarningMechanism Mechanism { get; } = mechanism;

    /// <summary>Whether <see cref="EstimateRemaining"/> needs the drive's reported remaining (a device query).</summary>
    public virtual bool NeedsReportedRemaining(EwLandmark ew) => !ew.IsSeen;

    /// <summary>
    /// The bytes still actually writable.
    /// </summary>
    /// <param name="ew">The built-in early-warning landmark.</param>
    /// <param name="bytesSinceEw">Bytes written since <paramref name="ew"/> fired (0 before).</param>
    /// <param name="reported">The drive's reported remaining (or its proxy); ignored unless
    ///  <see cref="NeedsReportedRemaining"/>.</param>
    public abstract long EstimateRemaining(EwLandmark ew, long bytesSinceEw, long reported);

    /// <summary>
    /// The bound on the bytes writable after an UNCERTAIN landmark (Design-Pew §7.3), from the reported remaining
    ///  sampled when it was captured.
    /// </summary>
    public abstract long UncertainRunwayCap(long reported);

    /// <summary>
    /// Selects the best available mechanism (Design-Pew §5.5): a matching measured calibration, else a synthesized
    ///  baseline from the capacity — ideal for an honest backend, a-priori otherwise — so a requested reserve is always
    ///  enforceable; else the backend's own early warning, surfaced 1:1.
    /// </summary>
    /// <param name="env">The drive and media snapshot.</param>
    /// <param name="mechanism">The resulting precision label.</param>
    /// <returns>The strategy, or <see langword="null"/> when the logical early warning can only surface the backend's
    ///  physical early warning 1:1 (no calibration possible: unknown capacity, or no media).</returns>
    public static EarlyWarningStrategy? Select(in EarlyWarningEnvironment env, out EarlyWarningMechanism mechanism)
    {
        if (!env.IsMediaLoaded)
        {
            mechanism = EarlyWarningMechanism.None;
            return null;
        }

        // Best: a matching, measured calibration.
        if (env.Measured is not null)
        {
            mechanism = EarlyWarningMechanism.Calibrated;
            return new CurveStrategy(env.Measured, mechanism);
        }

        bool backendHasEw = env.BackendMechanism is EarlyWarningMechanism.ProgrammableEarlyWarning
                                                  or EarlyWarningMechanism.HardwareEarlyWarning;

        // A pre-LTO / LTO-1..3 physical EW fires far too late to be the real mechanism — the a-priori curve is.
        bool ewIsUseful = backendHasEw && env.LtoGeneration >= c_minLtoGenerationWithUsefulEw;

        if (env.Capacity <= 0L)
        {
            // Capacity unknown: rely solely on the backend's physical EW if it has one.
            mechanism = ewIsUseful ? env.BackendMechanism : EarlyWarningMechanism.None;
            return null;
        }

        if (env.ReportsExactRemaining)
        {
            // Honest backend (un-emulated virtual): identity calibration — no margin, so the reserve fires exactly
            //  at TOC size and "space remaining" is the truth. This is what lets the multivolume tests tune to exact
            //  capacities, immune to a-priori constant changes.
            mechanism = EarlyWarningMechanism.Uncalibrated; // FIXME: Consider introducing EarlyWarningMechanism.Exact
            return new CurveStrategy(TapeCalibration.Ideal(env.ProfileKey, env.Capacity), mechanism);
        }

        // Synthesize an a-priori baseline so the reserve is honored even with no measured data. A backend physical
        //  EW, when present, opportunistically sharpens the tail estimate — hence the higher (Hardware/Programmable)
        //  precision label in that case.
        mechanism = ewIsUseful ? env.BackendMechanism : EarlyWarningMechanism.Uncalibrated;
        return new CurveStrategy(TapeCalibration.Apriori(env.ProfileKey, env.Capacity, env.LtoGeneration), mechanism);
    }

    // The first LTO generation whose built-in early warning leaves a useful runway (LTO-1..3 fire too late).
    private const int c_minLtoGenerationWithUsefulEw = 4;
}

/// <summary>
/// Today's mechanism (Design-RemainingAndEw): the calibrated <c>ReportedRemaining → ActualRemaining</c> curve before the
///  built-in early warning; after it, the precise per-cartridge byte count from the landmark
///  (<c>EwToEomDistance − bytesSinceEw</c>).
/// </summary>
/// <remarks>
/// The byte count is TRUSTED in the tail rather than combined with the curve: the curve is unreliable there — on
///  collapse drives (LTO-0..3) it has already dropped to ~0 while real capacity remains, so a min() would wrongly
///  abandon the writable tail. A CERTAIN landmark can never over-estimate (measured landmarks are exact; a-priori
///  landmarks are set ≤ the real runway). An UNCERTAIN one can — it may sit anywhere past the real crossing — so there
///  the byte count is capped by the curve sampled at capture (Design-Pew §7.3): pessimistic on a collapse drive, but
///  never an overrun.
/// </remarks>
internal sealed class CurveStrategy(ITapeCalibration calibration, EarlyWarningMechanism mechanism)
    : EarlyWarningStrategy(calibration, mechanism)
{
    public override long EstimateRemaining(EwLandmark ew, long bytesSinceEw, long reported)
    {
        if (ew.IsSeen)
            return Math.Max(0L, Math.Min(Calibration.EwToEomDistance, ew.RunwayCap) - bytesSinceEw);

        return Calibration.TranslateReportedToActual(reported);
    }

    public override long UncertainRunwayCap(long reported)
        => Calibration.TranslateReportedToActual(Math.Max(0L, reported));
}
