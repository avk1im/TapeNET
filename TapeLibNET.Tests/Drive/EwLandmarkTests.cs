using TapeLibNET.Drive;

namespace TapeLibNET.Tests.Drive;

/// <summary>
/// Pure unit tests for <see cref="EwLandmark"/> (Design-Pew §7.1): capture, byte counting across block-size changes, the
///  reposition rule, and the uncertain-landmark data (§7.3). No drive involved.
/// </summary>
public class EwLandmarkTests
{
    private const uint KiB = 1024U;
    private const uint MiB = 1024U * KiB;

    [Fact]
    public void Capture_OncePerPass_FirstWins()
    {
        var mark = new EwLandmark();
        Assert.False(mark.IsSeen);
        Assert.Equal(-1L, mark.EntryBlock);

        Assert.True(mark.Capture(100L));
        Assert.False(mark.Capture(200L)); // a later sighting never re-anchors deeper

        Assert.True(mark.IsSeen);
        Assert.Equal(100L, mark.EntryBlock);
        Assert.False(mark.IsUncertain);
        Assert.Equal(long.MaxValue, mark.RunwayCap);
    }

    [Fact]
    public void BytesSince_CountsBlocksFromTheAnchor()
    {
        var mark = new EwLandmark();
        Assert.Equal(0L, mark.BytesSince(50L, MiB)); // not seen

        mark.Capture(100L);
        Assert.Equal(0L, mark.BytesSince(100L, MiB));
        Assert.Equal(3L * MiB, mark.BytesSince(103L, MiB));
        Assert.Equal(0L, mark.BytesSince(90L, MiB)); // behind the anchor (within-zone retry): nothing counted
    }

    [Fact]
    public void BlockSizeChange_CarriesBytesInTheOldFrame()
    {
        var mark = new EwLandmark();
        mark.Capture(100L);

        // 2 blocks of 1 MiB, then the block size drops to 64 KiB and 4 more blocks follow.
        mark.OnBlockSizeChanging(102L, MiB);
        Assert.Equal(2L * MiB + 4L * 64 * KiB, mark.BytesSince(106L, 64 * KiB));

        // The zone entry is immovable — only the counting anchor moved.
        Assert.Equal(100L, mark.EntryBlock);
    }

    [Fact]
    public void BlockSizeChange_BeforeCapture_IsIgnored()
    {
        var mark = new EwLandmark();
        mark.OnBlockSizeChanging(10L, MiB);
        Assert.False(mark.IsSeen);
        Assert.Equal(0L, mark.BytesSince(20L, MiB));
    }

    [Fact]
    public void Reposition_WithinZone_KeepsTheLandmark()
    {
        var mark = new EwLandmark();
        mark.Capture(100L);

        Assert.False(mark.OnReposition(100L));
        Assert.False(mark.OnReposition(150L));
        Assert.True(mark.IsSeen);
    }

    [Fact]
    public void Reposition_BeforeEntry_DropsTheLandmark()
    {
        var mark = new EwLandmark();
        mark.Capture(100L, uncertain: true, runwayCap: 5L * MiB);

        Assert.True(mark.OnReposition(99L));
        Assert.False(mark.IsSeen);
        Assert.Equal(-1L, mark.EntryBlock);
        Assert.False(mark.IsUncertain);
        Assert.Equal(long.MaxValue, mark.RunwayCap);
        Assert.Equal(0L, mark.BytesSince(200L, MiB));
    }

    [Fact]
    public void Reposition_AfterEntryRemovedByBlockSizeChange_UsesImmovableEntry()
    {
        var mark = new EwLandmark();
        mark.Capture(100L);
        mark.OnBlockSizeChanging(120L, MiB); // anchor moves to 120, entry stays at 100

        Assert.False(mark.OnReposition(110L)); // still inside the zone
        Assert.True(mark.IsSeen);
        Assert.True(mark.OnReposition(99L));
    }

    [Fact]
    public void Capture_AtUnknownPosition_IsSeenButNeverDropped()
    {
        // A failed position query (-1) still records the sighting; the byte count stays 0 and a reposition cannot
        //  decide membership, so the landmark is kept.
        var mark = new EwLandmark();
        mark.Capture(-1L);

        Assert.True(mark.IsSeen);
        Assert.Equal(0L, mark.BytesSince(500L, MiB));
        Assert.False(mark.OnReposition(0L));
        Assert.True(mark.IsSeen);
    }

    [Fact]
    public void Uncertain_KeepsTheRunwayCap_ClampedAtZero()
    {
        var mark = new EwLandmark();
        mark.Capture(100L, uncertain: true, runwayCap: 7L * MiB);
        Assert.True(mark.IsUncertain);
        Assert.Equal(7L * MiB, mark.RunwayCap);

        var negative = new EwLandmark();
        negative.Capture(100L, uncertain: true, runwayCap: -5L);
        Assert.Equal(0L, negative.RunwayCap);
    }

    [Fact]
    public void Reset_ForgetsEverything()
    {
        var mark = new EwLandmark();
        mark.Capture(100L, uncertain: true, runwayCap: MiB);
        mark.OnBlockSizeChanging(110L, MiB);

        mark.Reset();

        Assert.False(mark.IsSeen);
        Assert.Equal(-1L, mark.EntryBlock);
        Assert.False(mark.IsUncertain);
        Assert.Equal(long.MaxValue, mark.RunwayCap);
        Assert.Equal(0L, mark.BytesSince(200L, MiB));
        Assert.True(mark.Capture(300L)); // capturable again
        Assert.Equal(0L, mark.BytesSince(300L, MiB)); // no stale carry
    }
}
