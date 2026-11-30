using TapeLibNET.Drive;
using TapeLibNET.Virtual;
using TapeLibNET.Calibration;
using Xunit.Abstractions;

namespace TapeLibNET.Tests.Calibration;


/// <summary>
/// Appending a new session to a cartridge whose end-of-data already lies in the early-warning zone
///  (Design-Pew F10). A new session (media reload) starts with no EW runtime state, so the drive must
///  rediscover where it is from the first append writes alone:
/// <list type="bullet">
///   <item>EOD inside the LOGICAL reserve but before the PHYSICAL EW: only the curve knows.</item>
///   <item>EOD past the physical EW: the first append write senses EW, but at the APPEND point, not at the
///   true zone entry — byte-counting the full EW→EOM runway from there would over-estimate.</item>
/// </list>
/// The invariant under test is the one the reserve exists for: when the append stops on logical EW, at
///  least the reserve is still truly writable (the TOC fits), and hard EOM is never hit.
/// </summary>
public class AppendIntoEwZoneTests(ITestOutputHelper output)
{
    private const long MiB = 1024L * 1024;
    private const long Capacity = 64L * MiB;

    // A generous 10% physical-EW zone (6.4 MiB) so both "before" and "inside" positions have room.
    private const double EwZonePercent = 10.0;

    private static VirtualTapeEwProfile Profile => VirtualTapeEwProfile.EmulatedOverreport(Capacity, ewZonePercent: EwZonePercent);
    private static long EwZone => Profile.EarlyWarningZone;

    // One measured calibration of the emulated drive, shared by all cases (the run is deterministic).
    private static readonly Lazy<ITapeCalibration> s_calibration = new(() =>
    {
        var (calDrive, _) = CalibrationAndLogicalEwTests.CreateDrive(Profile);
        ITapeCalibration? cal = new TapeCalibrator(calDrive) { Options = new() { SampleCount = 60 } }.Run();
        Assert.NotNull(cal);
        Assert.NotNull(cal!.EarlyWarning);
        return cal;
    });

    /// <summary>
    /// Session 1: writes content with NO reserve until the true remaining drops to
    ///  <paramref name="targetTrueRemaining"/>. Then reloads the medium — a new session — and loads the
    ///  calibration again, ready to append.
    /// </summary>
    private static (TapeDrive Drive, VirtualTapeMedia Media) PrepareCartridge(long targetTrueRemaining)
    {
        var (drive, backend) = CalibrationAndLogicalEwTests.CreateDrive(Profile);
        Assert.True(drive.AddCalibration(s_calibration.Value));

        Assert.True(drive.SetEarlyWarning(0));
        Assert.True(drive.MoveToPartition(MediaPartition.Content));
        Assert.True(drive.Rewind());

        int block = (int)drive.BlockSize;
        var data = CalibrationAndLogicalEwTests.IncompressibleBlock(block, seed: 61);
        while (backend.ContentMedia!.TrueRemaining > targetTrueRemaining)
        {
            int n = drive.WriteDirect(data, 0, block, out _, out _, out bool eom);
            Assert.False(eom, "Precondition: session 1 must not reach hard EOM");
            Assert.Equal(block, n);
        }
        long trueRemaining = backend.ContentMedia!.TrueRemaining;

        // New session: everything the drive learned about EW is gone.
        Assert.True(drive.ReloadMedia());
        Assert.True(drive.PrepareMedia());
        Assert.True(drive.IsCalibrationMatched);
        Assert.False(drive.IsPhysicalEarlyWarningSeen);
        Assert.Equal(trueRemaining, backend.ContentMedia!.TrueRemaining); // the medium kept its content

        return (drive, backend.ContentMedia!);
    }

    /// <summary>Appends at EOD with the given reserve until the drive reports EW (or anything stops it).</summary>
    private (long Appended, bool Ew, bool Eom) AppendUntilEarlyWarning(TapeDrive drive, VirtualTapeMedia media, long reserve)
    {
        Assert.True(drive.FastforwardToEnd(MediaPartition.Content));
        Assert.True(drive.SetEarlyWarning(reserve));

        int count = (int)drive.MaximumBlockSize; // multi-block writes also exercise the clamp
        var data = CalibrationAndLogicalEwTests.IncompressibleBlock(count, seed: 62);

        long appended = 0;
        for (int i = 0; i < 1000; i++)
        {
            int n = drive.WriteDirect(data, 0, count, out _, out bool ew, out bool eom);
            appended += n;
            output.WriteLine($"write #{i}: {n} B, ew={ew}, eom={eom}, physical EW seen={drive.IsPhysicalEarlyWarningSeen}, " +
                $"estimate={drive.EstimateActualRemaining()} B, true remaining={media.TrueRemaining} B");
            if (ew || eom || n == 0)
                return (appended, ew, eom);
        }
        Assert.Fail("Append did not stop");
        return default;
    }

    /// <summary>The invariant the reserve exists for: the append ended on EW, never on hard EOM, and wrote
    ///  nothing into the reserve — at least <c>min(reserve, before)</c> is still truly writable.</summary>
    private static void AssertReservePreserved(VirtualTapeMedia media, long reserve, long before,
        long appended, bool ew, bool eom, bool expectImmediateEw)
    {
        Assert.False(eom, "The append must never reach hard EOM");
        Assert.True(ew, "The append must end on (logical) early warning");
        long mustRemain = Math.Min(reserve, before);
        Assert.True(media.TrueRemaining >= mustRemain,
            $"Reserve violated: {media.TrueRemaining} B truly left < {mustRemain} B (reserve {reserve} B, appended {appended} B of {before} B)");
        if (expectImmediateEw)
            Assert.Equal(0L, appended);
    }

    [Theory]
    // EOD inside the logical reserve, before the physical EW: nothing may be appended.
    [InlineData(2.0, 10.0, true)]
    // EOD before the physical EW, small reserve: the append crosses the physical EW in this session.
    [InlineData(2.0, 1.0, false)]
    public void Append_EodBeforePhysicalEw_PreservesReserve(double mibBeforeEwZone, double reserveMiB, bool expectImmediateEw)
    {
        long reserve = (long)(reserveMiB * MiB);
        var (drive, media) = PrepareCartridge(EwZone + (long)(mibBeforeEwZone * MiB));
        Assert.False(media.IsInEarlyWarningZone);
        long before = media.TrueRemaining;
        Assert.True(before > EwZone, "Precondition: EOD before the physical EW zone");

        var (appended, ew, eom) = AppendUntilEarlyWarning(drive, media, reserve);

        AssertReservePreserved(media, reserve, before, appended, ew, eom, expectImmediateEw);
        if (!expectImmediateEw)
            Assert.True(appended > 0, "There was room to append ahead of the reserve");
    }

    [Theory]
    // EOD past the physical EW, the reserve still fits: the append must stop ahead of the reserve.
    [InlineData(4.0, 1.0, false)]
    // ...with a small reserve: crediting the whole EW→EOM runway from the append point would run into hard EOM.
    [InlineData(4.0, 0.25, false)]
    // EOD past the physical EW and already inside the reserve: nothing may be appended.
    [InlineData(4.0, 4.0, true)]
    public void Append_EodPastPhysicalEw_PreservesReserve(double mibIntoEwZone, double reserveMiB, bool expectImmediateEw)
    {
        long reserve = (long)(reserveMiB * MiB);
        var (drive, media) = PrepareCartridge(EwZone - (long)(mibIntoEwZone * MiB));
        long before = media.TrueRemaining;
        Assert.True(before < EwZone, "Precondition: EOD past the physical EW");

        var (appended, ew, eom) = AppendUntilEarlyWarning(drive, media, reserve);

        AssertReservePreserved(media, reserve, before, appended, ew, eom, expectImmediateEw);
    }

    [Fact]
    public void Append_EodPastPhysicalEw_EstimateDoesNotCreditFullRunway()
    {
        var (drive, media) = PrepareCartridge(EwZone - 4L * MiB);
        Assert.True(drive.FastforwardToEnd(MediaPartition.Content));
        Assert.True(drive.SetEarlyWarning(0));

        // One block at the append point: the drive senses the physical EW here, deep inside the zone.
        int block = (int)drive.BlockSize;
        var data = CalibrationAndLogicalEwTests.IncompressibleBlock(block, seed: 63);
        Assert.Equal(block, drive.WriteDirect(data, 0, block, out _, out _, out _));
        Assert.True(drive.IsPhysicalEarlyWarningSeen);

        // The estimate must not credit the whole EW→EOM runway from the append point. Allow one block of
        //  slack for the calibration's own error.
        long estimate = drive.EstimateActualRemaining();
        Assert.True(estimate <= media.TrueRemaining + block,
            $"Estimate {estimate} B over-credits the true remaining {media.TrueRemaining} B (runway {s_calibration.Value.EwToEomDistance} B)");
    }
}
