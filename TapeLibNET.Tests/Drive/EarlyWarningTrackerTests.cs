using Microsoft.Extensions.Logging.Abstractions;
using TapeLibNET.Calibration;
using TapeLibNET.Drive;

namespace TapeLibNET.Tests.Drive;

/// <summary>
/// Pure unit tests for <see cref="EarlyWarningTracker"/> (Design-Pew §7.1) against a fake <see cref="IEarlyWarningHost"/>:
///  the 1:1 surfacing, the reserve, the throttled poll, raise semantics, clamp and plan, landmark certainty (§7.3, F10),
///  repositioning, the write-position notification and the PEW landmark. No drive involved.
/// </summary>
public class EarlyWarningTrackerTests
{
    private const long MiB = 1024L * 1024;
    private const int BlockMiB = (int)MiB;

    #region *** Fixtures ***

    // A simulated tape: block position and reported remaining move with the writes; device queries are counted.
    private sealed class FakeHost : IEarlyWarningHost
    {
        public long Block;
        public uint Size = (uint)MiB;
        public long Cap;
        public long Reported;
        public int ReportedPolls;
        public int BlockQueries;

        long IEarlyWarningHost.CurrentBlock { get { BlockQueries++; return Block; } }
        uint IEarlyWarningHost.BlockSize => Size;
        long IEarlyWarningHost.Capacity => Cap;
        long IEarlyWarningHost.ReportedRemaining { get { ReportedPolls++; return Reported; } }
        string IEarlyWarningHost.LogPrefix => "Fake";
    }

    private static (EarlyWarningTracker Tracker, FakeHost Host) Create(
        long capacity, ITapeCalibration? calibration = null, long reserve = 0L)
    {
        var host = new FakeHost { Cap = capacity, Reported = capacity };
        var tracker = new EarlyWarningTracker(host, NullLogger.Instance);
        if (calibration is not null)
            tracker.SetStrategy(new CurveStrategy(calibration, EarlyWarningMechanism.Calibrated), EarlyWarningMechanism.Calibrated);
        tracker.Arm(reserve);
        return (tracker, host);
    }

    private static ITapeCalibration Ideal(long capacity) => TapeCalibration.Ideal("test", capacity);

    // Mirrors TapeDrive.WriteDirect's sequence (without the TOC plan): apply a pending raise, clamp, write, evaluate.
    private static (int Written, bool LogicalEw) Write(
        EarlyWarningTracker tracker, FakeHost host, int count, bool pew = false, bool ew = false)
    {
        tracker.ApplyPending();
        int toWrite = count - count % (int)host.Size;
        bool clamped = tracker.Clamp(ref toWrite);
        if (toWrite == 0)
        {
            tracker.OnNothingFits();
            return (0, true);
        }

        host.Block += toWrite / host.Size;
        host.Reported -= toWrite;
        tracker.OnEodMoved();
        return (toWrite, tracker.OnDataWritten(toWrite, pew, ew, clamped));
    }

    #endregion // *** Fixtures ***

    #region *** 1:1 Surfacing ***

    [Fact]
    public void NoReserve_SurfacesPhysicalEwOneToOne_Sticky_WithoutPolls()
    {
        var (t, h) = Create(100 * MiB);

        Assert.False(Write(t, h, BlockMiB).LogicalEw);
        Assert.True(Write(t, h, BlockMiB, ew: true).LogicalEw);
        Assert.True(Write(t, h, BlockMiB).LogicalEw);     // sticky

        Assert.True(t.Ew.IsSeen);
        Assert.Equal(2L, t.Ew.EntryBlock);                 // the post-write position of the sensing write
        Assert.False(t.Ew.IsUncertain);                    // a write of this pass preceded it
        Assert.Equal(1 * MiB, t.BytesAfterPhysicalEw());
        Assert.Equal(0, h.ReportedPolls);                  // no reserve, no strategy → no device query at all
    }

    [Fact]
    public void ReserveWithoutStrategy_SurfacesPhysicalEwOneToOne()
    {
        var (t, h) = Create(100 * MiB, reserve: 10 * MiB);
        h.Reported = 5 * MiB; // would be "below the reserve" — but without a strategy there is no estimate to act on

        Assert.True(Write(t, h, BlockMiB).LogicalEw);      // the clamp still guards the reserve with the raw figure
        Assert.True(t.IsLatched);
    }

    #endregion // *** 1:1 Surfacing ***

    #region *** Reserve ***

    [Fact]
    public void Reserve_FiresExactlyAtTheReserve_OnAnHonestCurve()
    {
        var (t, h) = Create(100 * MiB, Ideal(100 * MiB), reserve: 10 * MiB);

        int writes = 0;
        while (!Write(t, h, BlockMiB).LogicalEw)
            Assert.True(++writes < 200, "logical EW never fired");

        Assert.True(t.IsLatched);
        Assert.Equal(10 * MiB, h.Reported);                // honored to the block, not a byte early or late
    }

    [Fact]
    public void Reserve_PollsAreThrottledFarFromTheEnd()
    {
        var (t, h) = Create(1024 * MiB, Ideal(1024 * MiB), reserve: 1 * MiB);

        for (int i = 0; i < 100; i++)
            Assert.False(Write(t, h, BlockMiB).LogicalEw);

        // One estimate on the first write (clamp establishes the headroom), then one per poll interval (64 MiB ceiling).
        Assert.InRange(h.ReportedPolls, 1, 3);
    }

    [Fact]
    public void Reserve_AfterCertainEw_CountsDownTheRunway()
    {
        var cal = EarlyWarningStrategyTests.Measured();   // EwToEomDistance = 4 MiB
        var (t, h) = Create(100 * MiB, cal, reserve: 1 * MiB);
        h.Reported = 60 * MiB;

        Assert.False(Write(t, h, BlockMiB).LogicalEw);
        Assert.False(Write(t, h, BlockMiB, ew: true).LogicalEw);
        Assert.False(t.Ew.IsUncertain);

        int after = 0;
        while (!Write(t, h, BlockMiB).LogicalEw)
            Assert.True(++after < 10, "logical EW never fired");

        Assert.Equal(3 * MiB, t.BytesAfterPhysicalEw());  // 4 MiB runway − 1 MiB reserve
        Assert.Equal(1 * MiB, t.EstimateRemaining());
    }

    #endregion // *** Reserve ***

    #region *** Raise ***

    [Fact]
    public void Raise_NeverArms_NeverLowers_LargestWins_ArmDropsPending()
    {
        var (t, _) = Create(100 * MiB);

        t.Raise(5 * MiB);
        Assert.False(t.ApplyPending());                    // never arms a reserve
        Assert.Equal(0L, t.Reserve);

        t.Arm(10 * MiB);
        t.Raise(5 * MiB);
        Assert.False(t.ApplyPending());                    // never lowers
        Assert.Equal(10 * MiB, t.Reserve);

        t.Raise(20 * MiB);
        t.Raise(15 * MiB);
        Assert.True(t.ApplyPending());                     // collapsed into the largest
        Assert.Equal(20 * MiB, t.Reserve);
        Assert.False(t.ApplyPending());                    // consumed

        t.Raise(30 * MiB);
        t.Arm(10 * MiB);                                   // a raise belongs to the set it was made for
        Assert.False(t.ApplyPending());
        Assert.Equal(10 * MiB, t.Reserve);

        t.Disarm();
        Assert.Equal(0L, t.Reserve);
    }

    [Fact]
    public void Raise_KeepsTheLandmark_AndTakesEffectOnTheNextWrite()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured(), reserve: 1 * MiB);
        h.Reported = 60 * MiB;
        Write(t, h, BlockMiB);
        Write(t, h, BlockMiB, ew: true);                   // EW at block 2: 4 MiB runway, 3 MiB headroom
        Assert.False(t.IsLatched);

        t.Raise(4 * MiB);                                  // the whole runway
        var (written, logicalEw) = Write(t, h, BlockMiB);

        Assert.Equal(0, written);                          // nothing fits ahead of the raised reserve
        Assert.True(logicalEw);
        Assert.True(t.IsLatched);
        Assert.Equal(4 * MiB, t.Reserve);
        Assert.True(t.Ew.IsSeen);                          // the landmark survived the raise (TR-3)
        Assert.Equal(2L, t.Ew.EntryBlock);
    }

    #endregion // *** Raise ***

    #region *** Clamp & Plan ***

    [Fact]
    public void Clamp_AlignsToTheBlockSize_AndReportsNothingFits()
    {
        var (t, h) = Create(100 * MiB, Ideal(100 * MiB), reserve: 10 * MiB);
        h.Size = 64 * 1024;
        h.Reported = 10 * MiB + 512 * 1024 + 100;          // 512 KiB + a fraction of a block ahead of the reserve

        int toWrite = BlockMiB;
        Assert.True(t.Clamp(ref toWrite));
        Assert.Equal(512 * 1024, toWrite);

        h.Reported = 10 * MiB;
        toWrite = BlockMiB;
        Assert.True(t.Clamp(ref toWrite));
        Assert.Equal(0, toWrite);
    }

    [Fact]
    public void Clamp_InactiveWithoutReserveOrWhenLatched()
    {
        var (t, h) = Create(100 * MiB, Ideal(100 * MiB));
        h.Reported = 1;
        int toWrite = BlockMiB;
        Assert.False(t.Clamp(ref toWrite));
        Assert.Equal(BlockMiB, toWrite);
        Assert.Equal(0, h.ReportedPolls);

        t.Arm(10 * MiB);
        t.OnNothingFits();
        Assert.True(t.IsLatched);
        Assert.False(t.Clamp(ref toWrite));
        Assert.Equal(BlockMiB, toWrite);
    }

    [Fact]
    public void Plan_TrimsToTheLargestPrefixThatLeavesItsReserve_AndGrowsTheReserve()
    {
        var (t, h) = Create(100 * MiB, Ideal(100 * MiB), reserve: 1 * MiB);
        h.Reported = 10 * MiB;

        // Each block starts a file whose TOC entry needs 1 MiB more: b + (1 + b) ≤ 10 → b = 4.
        int toWrite = 8 * BlockMiB;
        Assert.True(t.PlanAgainstTocReserve(ref toWrite, b => (1 + b) * MiB));
        Assert.Equal(4 * BlockMiB, toWrite);
        Assert.Equal(5 * MiB, t.Reserve);

        // A write that fits whole is not trimmed, and the reserve never drops.
        toWrite = 1 * BlockMiB;
        Assert.False(t.PlanAgainstTocReserve(ref toWrite, b => 1 * MiB));
        Assert.Equal(1 * BlockMiB, toWrite);
        Assert.Equal(5 * MiB, t.Reserve);
    }

    [Fact]
    public void Plan_WithoutReserve_DoesNothing()
    {
        var (t, h) = Create(100 * MiB, Ideal(100 * MiB));
        int toWrite = 8 * BlockMiB;
        Assert.False(t.PlanAgainstTocReserve(ref toWrite, b => 99 * MiB));
        Assert.Equal(8 * BlockMiB, toWrite);
        Assert.Equal(0L, t.Reserve);
        Assert.Equal(0, h.ReportedPolls);
    }

    #endregion // *** Clamp & Plan ***

    #region *** Landmark Certainty (F10) ***

    [Fact]
    public void Ew_OnTheFirstWriteOfAPass_IsUncertain_AndCappedByTheCurve()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured());
        h.Reported = 5 * MiB;                              // after the write: 4 MiB → the curve says 2 MiB actual

        Write(t, h, BlockMiB, ew: true);

        Assert.True(t.Ew.IsUncertain);
        Assert.Equal(2 * MiB, t.Ew.RunwayCap);
        Assert.Equal(2 * MiB, t.EstimateRemaining());      // not the 4 MiB runway
        Write(t, h, BlockMiB);
        Assert.Equal(1 * MiB, t.EstimateRemaining());
    }

    [Fact]
    public void Ew_AfterAWriteOfThePass_IsCertain_WithoutACapPoll()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured());
        h.Reported = 6 * MiB;

        Write(t, h, BlockMiB);
        int polls = h.ReportedPolls;
        Write(t, h, BlockMiB, ew: true);

        Assert.False(t.Ew.IsUncertain);
        Assert.Equal(long.MaxValue, t.Ew.RunwayCap);
        Assert.Equal(polls, h.ReportedPolls);              // no reserve → nothing polled, not even for a cap
        Assert.Equal(4 * MiB, t.EstimateRemaining());      // the full runway
    }

    [Fact]
    public void Ew_AfterMovingAhead_IsUncertainAgain()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured());
        h.Reported = 20 * MiB;

        Write(t, h, BlockMiB);
        t.OnMovedAhead();                                  // e.g. a seek to EOD for an append
        h.Block += 10;
        h.Reported = 5 * MiB;
        Write(t, h, BlockMiB, ew: true);

        Assert.True(t.Ew.IsUncertain);
    }

    [Fact]
    public void Ew_AfterATapemark_IsCertain()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured());
        h.Reported = 6 * MiB;

        h.Block++;
        t.OnTapemarksWritten(pew: false, physicalEw: false);
        Write(t, h, BlockMiB, ew: true);

        Assert.False(t.Ew.IsUncertain);
    }

    [Fact]
    public void Ew_WithoutStrategy_UncertainButUncapped()
    {
        var (t, h) = Create(100 * MiB);
        Write(t, h, BlockMiB, ew: true);

        Assert.True(t.Ew.IsUncertain);
        Assert.Equal(long.MaxValue, t.Ew.RunwayCap);
        Assert.Equal(0, h.ReportedPolls);
    }

    #endregion // *** Landmark Certainty (F10) ***

    #region *** Repositioning & Block Size ***

    [Fact]
    public void Reposition_ClearsTheLatch_DropsLandmarksOnlyBeforeTheirEntry()
    {
        var (t, h) = Create(100 * MiB);
        h.Block = 9;
        Write(t, h, BlockMiB, pew: true);                  // PEW at block 10
        Write(t, h, BlockMiB, ew: true);                   // EW at block 11
        Assert.True(t.IsLatched);

        t.OnRepositioned(11);
        Assert.False(t.IsLatched);
        Assert.True(t.Ew.IsSeen);
        Assert.True(t.Pew.IsSeen);

        t.OnRepositioned(10);                              // before the EW entry, still within the PEW zone
        Assert.False(t.Ew.IsSeen);
        Assert.True(t.Pew.IsSeen);

        t.OnRepositioned(3);
        Assert.False(t.Pew.IsSeen);
    }

    [Fact]
    public void Reposition_WithinTheZone_RefiresOnTheNextWrite()
    {
        var cal = EarlyWarningStrategyTests.Measured();
        var (t, h) = Create(100 * MiB, cal, reserve: 1 * MiB);
        h.Reported = 60 * MiB;
        Write(t, h, BlockMiB);
        Write(t, h, BlockMiB, ew: true);
        for (int i = 0; !Write(t, h, BlockMiB).LogicalEw; i++)
            Assert.True(i < 10, "logical EW never fired");

        h.Block -= 1;                                      // a one-block retry
        t.OnRepositioned(h.Block);
        Assert.False(t.IsLatched);

        Assert.True(Write(t, h, BlockMiB).LogicalEw);      // still within the reserve
        Assert.False(t.Ew.IsUncertain);                    // the landmark survived — not re-captured deeper
    }

    [Fact]
    public void BlockSizeChange_QueriesThePositionOnlyWithALandmark()
    {
        var (t, h) = Create(100 * MiB);
        t.OnBlockSizeChanging(h.Size);
        Assert.Equal(0, h.BlockQueries);

        Write(t, h, BlockMiB);
        Write(t, h, BlockMiB, ew: true);                   // EW at block 2
        Write(t, h, BlockMiB);                             // block 3: 1 MiB after EW

        int queries = h.BlockQueries;
        t.OnBlockSizeChanging(h.Size);
        Assert.Equal(queries + 1, h.BlockQueries);

        h.Size = 64 * 1024;
        h.Block += 4;
        Assert.Equal(1 * MiB + 4 * 64 * 1024, t.BytesAfterPhysicalEw());
    }

    #endregion // *** Repositioning & Block Size ***

    #region *** Write-Position Notification ***

    [Fact]
    public void Notification_ReplacesTheStaleFigureForDecisions_UntilEodMoves()
    {
        // Stale drive figure: EOD is near the end, but we overwrite from early on the tape.
        var (stale, hs) = Create(100 * MiB, Ideal(100 * MiB), reserve: 10 * MiB);
        hs.Reported = 5 * MiB;
        int toWrite = BlockMiB;
        Assert.True(stale.Clamp(ref toWrite));
        Assert.Equal(0, toWrite);                          // would be a premature EW without the notification

        var (t, h) = Create(100 * MiB, Ideal(100 * MiB), reserve: 10 * MiB);
        h.Reported = 5 * MiB;
        t.NotifyWritePosition(20 * MiB);
        Assert.True(t.HasWritePositionNotification);
        toWrite = BlockMiB;
        Assert.False(t.Clamp(ref toWrite));                // the proxy: 100 − 20 = 80 MiB
        Assert.Equal(BlockMiB, toWrite);
        Assert.Equal(5 * MiB, t.EstimateRemaining());      // the public estimate stays on the drive figure

        t.OnEodMoved();
        Assert.False(t.HasWritePositionNotification);

        t.NotifyWritePosition(20 * MiB);
        t.NotifyWritePosition(-1L);                        // explicit clear
        Assert.False(t.HasWritePositionNotification);
    }

    #endregion // *** Write-Position Notification ***

    #region *** PEW Landmark & Reset ***

    [Fact]
    public void Pew_IsCapturedOnce_WithoutACapPoll_AndDoesNotFireTheLogicalEw()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured());
        h.Reported = 20 * MiB;

        Assert.False(Write(t, h, BlockMiB, pew: true).LogicalEw);  // reserved: no PEW strategy yet
        Assert.False(Write(t, h, BlockMiB, pew: true).LogicalEw);

        Assert.True(t.Pew.IsSeen);
        Assert.Equal(1L, t.Pew.EntryBlock);                // first sighting wins
        Assert.Equal(long.MaxValue, t.Pew.RunwayCap);      // the curve cap is for the built-in EW only
        Assert.Equal(0, h.ReportedPolls);
        Assert.False(t.Ew.IsSeen);
    }

    [Fact]
    public void Pew_ViaTapemark_IsCaptured()
    {
        var (t, h) = Create(100 * MiB);
        h.Block = 7;
        t.OnTapemarksWritten(pew: true, physicalEw: false);

        Assert.True(t.Pew.IsSeen);
        Assert.Equal(7L, t.Pew.EntryBlock);
        Assert.False(t.IsLatched);                         // a tapemark leaves the logical EW to the next data write
    }

    [Fact]
    public void Reset_KeepsReserveAndStrategy_DropsEverythingElse()
    {
        var (t, h) = Create(100 * MiB, EarlyWarningStrategyTests.Measured(), reserve: 1 * MiB);
        h.Reported = 60 * MiB;
        Write(t, h, BlockMiB, pew: true);
        Write(t, h, BlockMiB, ew: true);
        t.OnNothingFits();
        t.Raise(2 * MiB);

        t.Reset();

        Assert.False(t.IsLatched);
        Assert.False(t.Ew.IsSeen);
        Assert.False(t.Pew.IsSeen);
        Assert.False(t.ApplyPending());                    // the pending raise is gone
        Assert.Equal(1 * MiB, t.Reserve);
        Assert.NotNull(t.Strategy);
        Assert.Equal(EarlyWarningMechanism.Calibrated, t.Mechanism);

        Write(t, h, BlockMiB, ew: true);
        Assert.True(t.Ew.IsUncertain);                     // a new pass
    }

    #endregion // *** PEW Landmark & Reset ***
}
