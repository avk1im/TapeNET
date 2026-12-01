using TapeLibNET.Calibration;
using TapeLibNET.Drive;

namespace TapeLibNET.Tests.Drive;

/// <summary>
/// Pure unit tests for <see cref="EarlyWarningStrategy"/> (Design-Pew §7.1): the mechanism selection table (§5.5) and
///  the <see cref="CurveStrategy"/> arithmetic, including the uncertain-landmark cap (§7.3, F10). No drive involved.
/// </summary>
public class EarlyWarningStrategyTests
{
    private const long MiB = 1024L * 1024;
    private const string Key = "test-profile";
    private const long Capacity = 1024 * MiB;

    #region *** Fixtures ***

    // A measured calibration of a 100 MiB medium over-reporting by 10 MiB at BOM, with physical EW 4 MiB before EOM.
    //  Curve (reported → actual): (2,0) (6,4) (58,50) (110,100) MiB.
    internal static TapeCalibration Measured() => TapeCalibration.FromMeasurements(
        Key, reportedCapacityAtBom: 110 * MiB, capacityActual: 100 * MiB,
        rawSamples: [(0L, 110 * MiB), (50 * MiB, 58 * MiB), (96 * MiB, 6 * MiB), (100 * MiB, 2 * MiB)],
        earlyWarning: (96 * MiB, 6 * MiB));

    private static EarlyWarningEnvironment Env(
        bool media = true, ITapeCalibration? measured = null,
        EarlyWarningMechanism backend = EarlyWarningMechanism.HardwareEarlyWarning,
        int gen = 5, long capacity = Capacity, bool exact = false)
        => new(media, measured, backend, gen, capacity, exact, Key);

    private static EwLandmark Seen(long block = 100L, bool uncertain = false, long cap = long.MaxValue)
    {
        var mark = new EwLandmark();
        mark.Capture(block, uncertain, cap);
        return mark;
    }

    #endregion // *** Fixtures ***

    #region *** Select ***

    [Fact]
    public void Select_NoMedia_None()
    {
        var s = EarlyWarningStrategy.Select(Env(media: false, measured: Measured()), out var mech);
        Assert.Null(s);
        Assert.Equal(EarlyWarningMechanism.None, mech);
    }

    [Fact]
    public void Select_Measured_WinsOverEverything()
    {
        var cal = Measured();
        var s = Assert.IsType<CurveStrategy>(
            EarlyWarningStrategy.Select(Env(measured: cal, exact: true, capacity: 0L), out var mech));

        Assert.Same(cal, s.Calibration);
        Assert.Equal(EarlyWarningMechanism.Calibrated, mech);
        Assert.Equal(mech, s.Mechanism);
    }

    [Theory]
    [InlineData(EarlyWarningMechanism.HardwareEarlyWarning, 4, EarlyWarningMechanism.HardwareEarlyWarning)]
    [InlineData(EarlyWarningMechanism.ProgrammableEarlyWarning, 6, EarlyWarningMechanism.ProgrammableEarlyWarning)]
    [InlineData(EarlyWarningMechanism.HardwareEarlyWarning, 3, EarlyWarningMechanism.None)]   // fires too late
    [InlineData(EarlyWarningMechanism.HardwareEarlyWarning, 0, EarlyWarningMechanism.None)]
    [InlineData(EarlyWarningMechanism.None, 6, EarlyWarningMechanism.None)]
    public void Select_UnknownCapacity_SurfacesUsefulBackendEwOnly(
        EarlyWarningMechanism backend, int gen, EarlyWarningMechanism expected)
    {
        var s = EarlyWarningStrategy.Select(Env(backend: backend, gen: gen, capacity: 0L), out var mech);
        Assert.Null(s);
        Assert.Equal(expected, mech);
    }

    [Fact]
    public void Select_ExactBackend_IdentityCurveWithoutLandmark()
    {
        var s = Assert.IsType<CurveStrategy>(EarlyWarningStrategy.Select(Env(exact: true), out var mech));

        Assert.Equal(EarlyWarningMechanism.Uncalibrated, mech);
        Assert.Equal(0L, s.Calibration.EwToEomDistance);
        Assert.Equal(123 * MiB, s.Calibration.TranslateReportedToActual(123 * MiB));
    }

    [Theory]
    [InlineData(EarlyWarningMechanism.HardwareEarlyWarning, 4, EarlyWarningMechanism.HardwareEarlyWarning)]
    [InlineData(EarlyWarningMechanism.ProgrammableEarlyWarning, 5, EarlyWarningMechanism.ProgrammableEarlyWarning)]
    [InlineData(EarlyWarningMechanism.HardwareEarlyWarning, 3, EarlyWarningMechanism.Uncalibrated)]
    [InlineData(EarlyWarningMechanism.None, 6, EarlyWarningMechanism.Uncalibrated)]
    public void Select_KnownCapacity_AprioriCurve(
        EarlyWarningMechanism backend, int gen, EarlyWarningMechanism expected)
    {
        var s = Assert.IsType<CurveStrategy>(EarlyWarningStrategy.Select(Env(backend: backend, gen: gen), out var mech));

        Assert.Equal(expected, mech);
        var apriori = TapeCalibration.Apriori(Key, Capacity, gen);
        Assert.Equal(apriori.EwToEomDistance, s.Calibration.EwToEomDistance);
        Assert.Equal(apriori.TranslateReportedToActual(Capacity / 2), s.Calibration.TranslateReportedToActual(Capacity / 2));
        Assert.True(s.Calibration.TranslateReportedToActual(Capacity / 2) < Capacity / 2); // conservative margin
    }

    #endregion // *** Select ***

    #region *** CurveStrategy ***

    [Fact]
    public void Curve_BeforeEw_TranslatesReported()
    {
        var s = new CurveStrategy(Measured(), EarlyWarningMechanism.Calibrated);
        var ew = new EwLandmark();

        Assert.True(s.NeedsReportedRemaining(ew));
        Assert.Equal(50 * MiB, s.EstimateRemaining(ew, 0L, 58 * MiB));
        Assert.Equal(2 * MiB, s.EstimateRemaining(ew, 0L, 4 * MiB));  // interpolated (2,0)–(6,4)
        Assert.Equal(0L, s.EstimateRemaining(ew, 0L, 0L));            // clamp low
    }

    [Fact]
    public void Curve_AfterCertainLandmark_CountsDownTheRunway()
    {
        var s = new CurveStrategy(Measured(), EarlyWarningMechanism.Calibrated);
        var ew = Seen();

        Assert.False(s.NeedsReportedRemaining(ew));
        Assert.Equal(4 * MiB, s.EstimateRemaining(ew, 0L, reported: 999 * MiB)); // reported is ignored
        Assert.Equal(1 * MiB, s.EstimateRemaining(ew, 3 * MiB, reported: 0L));
        Assert.Equal(0L, s.EstimateRemaining(ew, 9 * MiB, reported: 0L));         // never negative
    }

    [Fact]
    public void Curve_AfterUncertainLandmark_CappedByTheCurveAtCapture()
    {
        var s = new CurveStrategy(Measured(), EarlyWarningMechanism.Calibrated);

        // Reported 4 MiB at capture → the curve says only 2 MiB actually remain: the cap wins over the 4 MiB runway.
        long cap = s.UncertainRunwayCap(4 * MiB);
        Assert.Equal(2 * MiB, cap);

        var ew = Seen(uncertain: true, cap: cap);
        Assert.Equal(2 * MiB, s.EstimateRemaining(ew, 0L, 0L));
        Assert.Equal(1 * MiB, s.EstimateRemaining(ew, 1 * MiB, 0L));
        Assert.Equal(0L, s.EstimateRemaining(ew, 5 * MiB, 0L));

        // A cap above the runway leaves the runway in charge.
        var loose = Seen(uncertain: true, cap: s.UncertainRunwayCap(58 * MiB));
        Assert.Equal(4 * MiB, s.EstimateRemaining(loose, 0L, 0L));
    }

    [Fact]
    public void Curve_UncertainRunwayCap_NegativeReportedIsZero()
    {
        var s = new CurveStrategy(Measured(), EarlyWarningMechanism.Calibrated);
        Assert.Equal(0L, s.UncertainRunwayCap(-1L));
    }

    #endregion // *** CurveStrategy ***
}
