namespace TapeLibNET.Drive;

/// <summary>
/// One physical early-warning landmark on the content partition (Design-Pew §7.1): where its signal first fired on
///  the current pass, and the bytes written since — counted from the drive's authoritative block position and carried
///  across block-size changes. Pure state: the caller supplies block positions and block sizes, so it needs no drive.
/// <para>
/// Used for the drive's built-in early warning (the anchor of the precise tail estimate) and — reserved — for the
///  programmable early warning (PEW).
/// </para>
/// </summary>
internal sealed class EwLandmark
{
    private long m_anchorBlock = -1L;   // counting origin; re-anchored on a block-size change
    private long m_carry = 0L;          // bytes-since frozen across block-size changes

    /// <summary>The signal has fired this pass.</summary>
    public bool IsSeen { get; private set; }

    /// <summary>Immovable block where the signal first fired (zone-membership test); −1 when not seen. Unlike the
    ///  counting anchor it does not move on a block-size change.</summary>
    public long EntryBlock { get; private set; } = -1L;

    /// <summary>
    /// The signal was already asserted on the FIRST write of a pass (after a mount or a reposition), so its true
    ///  crossing lies somewhere before <see cref="EntryBlock"/>, at an unknown distance: the bytes counted from here
    ///  UNDER-count the zone already used (Design-Pew §7.3, F10).
    /// </summary>
    public bool IsUncertain { get; private set; }

    /// <summary>
    /// Upper bound on the bytes writable after the landmark, known from another source when it was captured — the
    ///  calibrated curve, for an <see cref="IsUncertain">uncertain</see> landmark. <see cref="long.MaxValue"/>: none.
    /// </summary>
    public long RunwayCap { get; private set; } = long.MaxValue;

    /// <summary>
    /// Captures the landmark at <paramref name="block"/> unless already seen this pass.
    /// </summary>
    /// <returns><see langword="true"/> when captured now.</returns>
    public bool Capture(long block, bool uncertain = false, long runwayCap = long.MaxValue)
    {
        if (IsSeen)
            return false;

        IsSeen = true;
        EntryBlock = block;
        m_anchorBlock = block;
        m_carry = 0L;
        IsUncertain = uncertain;
        RunwayCap = Math.Max(0L, runwayCap);
        return true;
    }

    /// <summary>
    /// Applies a reposition to <paramref name="block"/>: the landmark is dropped only when the tape moved BEFORE
    ///  where the signal first fired. A move within the zone (a retry a few blocks back) keeps it, since losing it
    ///  would let a later re-detection anchor DEEPER and over-estimate the remaining room.
    /// </summary>
    /// <returns><see langword="true"/> when the landmark was dropped.</returns>
    public bool OnReposition(long block)
    {
        if (!IsSeen || EntryBlock < 0L || block >= EntryBlock)
            return false;

        Reset();
        return true;
    }

    /// <summary>
    /// Freezes the bytes counted so far in the OLD block-size frame and re-anchors at <paramref name="block"/>, so the
    ///  counting continues in the new frame. Call BEFORE the block size changes.
    /// </summary>
    public void OnBlockSizeChanging(long block, uint oldBlockSize)
    {
        if (m_anchorBlock < 0L)
            return;
        if (block > m_anchorBlock)
            m_carry += (block - m_anchorBlock) * (long)oldBlockSize;
        m_anchorBlock = block;
    }

    /// <summary>Bytes written since the landmark at <paramref name="block"/> (0 before it fired).</summary>
    public long BytesSince(long block, uint blockSize)
    {
        if (m_anchorBlock < 0L)
            return 0L;
        long spaced = block > m_anchorBlock ? (block - m_anchorBlock) * (long)blockSize : 0L;
        return m_carry + spaced;
    }

    /// <summary>Forgets the landmark (media (un)load, reposition before it, calibration run).</summary>
    public void Reset()
    {
        IsSeen = false;
        EntryBlock = -1L;
        m_anchorBlock = -1L;
        m_carry = 0L;
        IsUncertain = false;
        RunwayCap = long.MaxValue;
    }
}
