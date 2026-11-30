using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using TapeLibNET.Media;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace TapeLibNET.Drive;


/// <summary>
/// LTO SCSI pass-through DIRECT (SPTD) write path for <see cref="TapeDriveWin32Backend"/>.
/// <para>
/// This partial class provides a <c>WriteFile</c> equivalent built on
/// <c>IOCTL_SCSI_PASS_THROUGH_DIRECT</c> + SCSI <c>WRITE(6)</c>, so the caller can
/// OBSERVE the Early-Warning (EW), Programmable-Early-Warning (PEW), and physical
/// End-Of-Medium (EOM) conditions that the Windows tape class driver (tape.sys) hides
/// behind a successful <see cref="TapeDriveWin32Backend.Write"/>.
/// </para>
/// <para>
/// SSC / LTO sense semantics this code relies on (see the IBM LTO SCSI Reference and
/// Ultrium sense-data tables):
/// <list type="bullet">
/// <item><description>
/// <b>Programmable Early Warning (PEW) during WRITE:</b> the data IS accepted, the command
/// returns CHECK CONDITION (0x02), sense key = NO SENSE, ASC/ASCQ = <b>00h/07h</b>
/// (PROGRAMMABLE-EARLY-WARNING DETECTED), and per SSC-4/5 the EOM bit IS set (so the EOM bit
/// alone cannot tell PEW from the built-in EW — only the ASC/ASCQ can). This is the
/// earlier, host-configured trip point (see <see cref="SetProgrammableEarlyWarningSize"/>),
/// distinct from — and closer to BOP than — the built-in EW below. Requires PEWS support
/// (LTO-5+, some firmware-updated LTO-4; probe, don't assume).
/// </description></item>
/// <item><description>
/// <b>Built-in Early Warning during WRITE:</b> the data IS accepted, CHECK CONDITION (0x02),
/// sense key = NO SENSE (0x0) or RECOVERED ERROR (0x1), the EOM bit (sense byte 2, bit 6) = 1,
/// and INFORMATION (residual) = 0.
/// </description></item>
/// <item><description>
/// <b>Physical EOM during WRITE:</b> the data is NOT written, CHECK CONDITION,
/// sense key = VOLUME OVERFLOW (0x0D) and/or ASC/ASCQ = 00/02, EOM bit = 1,
/// INFORMATION (residual) = the un-written amount.
/// </description></item>
/// <item><description>
/// <b>Filemark:</b> sense byte 2, bit 7.
/// </description></item>
/// </list>
/// </para>
/// <para>
/// Reuses the SPTI constants and error/logging plumbing already defined in the
/// <c>TapeDriveWin32Backend.Lto</c> partial (<c>c_scsiDataOut</c>, <c>c_scsiDataIn</c>,
/// <c>c_senseBufferSize</c>, <c>c_sptiDefaultTimeoutSec</c>).
/// </para>
/// <para>
/// <b>IMPORTANT:</b> do NOT interleave <see cref="TapeDriveWin32Backend.Write"/> (WriteFile)
/// and <see cref="ScsiWriteDirect"/> on the same session. Pick one writer per open handle so
/// the class driver's notion of position stays coherent with the drive.
/// </para>
/// <para>
/// <b>Transfer-size note:</b> <c>IOCTL_SCSI_PASS_THROUGH_DIRECT</c> hands the miniport the caller's
/// data buffer directly, so ONE command is bounded by the adapter's <c>MaximumTransferLength</c> and,
/// more tightly, its <c>MaximumPhysicalPages</c> (scatter/gather fragment budget) — typically ~1 MB.
/// <c>WriteFile</c> reaches multi-MB transfers because tape.sys splits the request into adapter-sized
/// SRBs internally. <see cref="ScsiWriteDirect"/> replicates that: in fixed-block mode it CHUNKS a
/// large write into back-to-back <c>WRITE(6)</c> commands, each carrying the largest whole number of
/// blocks that fits one SRB (<see cref="MaxScsiDirectTransfer"/>), so callers may pass any length that
/// is a multiple of the block size. Variable-block mode cannot be chunked (the whole buffer is one
/// logical block) and still requires a single transfer within the SRB ceiling.
/// </para>
/// <para>
/// <b>Buffer alignment (zero-copy fast path):</b> the miniport locks the caller's buffer into a
/// scatter/gather list, so a page-aligned buffer occupies the fewest fragments and can be DMA'd
/// DIRECTLY. <see cref="SendScsiCommandDirect"/> auto-detects alignment from the pinned pointer: an
/// already page-aligned payload (e.g. a <see cref="TapeWriteBuffer"/> POH window) is pinned and used
/// in place with NO copy; a misaligned payload is copied once into a reusable page-aligned native
/// scratch buffer. No "isAligned" flag has to cross the API boundary — the memory is self-describing.
/// </para>
/// </summary>
public partial class TapeDriveWin32Backend
{
    #region *** SPTD Structures & Constants ***

    // CTL_CODE(IOCTL_SCSI_BASE=0x0004, function=0x0405, METHOD_BUFFERED=0, FILE_READ|WRITE) = 0x0004D014.
    // The control block (SPTD + sense) is still METHOD_BUFFERED; only the DATA travels
    //  via the separately-pinned DataBuffer pointer.
    private const uint c_ioctlScsiPassThroughDirect = 0x0004D014u;

    // SCSI status codes
    private const byte c_scsiStatusGood = 0x00;
    private const byte c_scsiStatusCheckCondition = 0x02;

    // Sense keys of interest (fixed-format sense byte 2, low nibble)
    private const byte c_senseKeyNoSense = 0x00;
    private const byte c_senseKeyRecoveredError = 0x01;
    private const byte c_senseKeyNotReady = 0x02;
    private const byte c_senseKeyVolumeOverflow = 0x0D;

    // ASC/ASCQ pairs (sense bytes 12/13)
    private const byte c_ascNoAdditionalSense = 0x00; // ASC 0x00
    private const byte c_ascqEndOfPartition = 0x02; // ASC/ASCQ 00/02 = EOM / END-OF-PARTITION
    private const byte c_ascqProgrammableEw = 0x07; // ASC/ASCQ 00/07 = PROGRAMMABLE-EARLY-WARNING DETECTED
    private const byte c_ascMediumNotPresent = 0x3A; // ASC 3A = MEDIUM NOT PRESENT (ASCQ refines)
    private const byte c_ascqMediumNotPresentTrayOpen = 0x02; // highest ASCQ meaning "truly absent" (00 / 01 tray closed / 02 tray open)

    // Opcodes
    private const byte c_scsiOpTestUnitReady = 0x00;
    private const byte c_scsiOpWrite6 = 0x0A;
    private const byte c_scsiOpWriteFilemarks6 = 0x10;

    // WRITE(6) byte-1 FIXED bit
    private const byte c_write6FixedBit = 0x01;

    // WRITE(6) transfer length is 24-bit
    private const uint c_write6MaxTransferLength = 0x00FFFFFFu;

    // SCSI_PASS_THROUGH_DIRECT: like SCSI_PASS_THROUGH but the payload lives in its own
    //  pinned region referenced by DataBuffer (a real pointer), NOT appended after sense.
    //  Suitable for large tape data blocks.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SCSI_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public void* DataBuffer;       // separate, pinned data region
        public uint SenseInfoOffset;  // offset of sense within the control buffer
        public fixed byte Cdb[16];
    }

    #endregion

    #region *** SPTD Outcome ***

    /// <summary>
    /// Decoded result of a single SPTD command: transport status, SCSI status, and the
    /// fixed-format sense fields we care about for tape write flow control.
    /// </summary>
    public readonly struct ScsiDirectOutcome
    {
        public bool TransportOk { get; init; } // DeviceIoControl itself succeeded
        public byte ScsiStatus { get; init; } // 0x00 GOOD, 0x02 CHECK CONDITION
        public bool SenseValid { get; init; }
        public bool Filemark { get; init; } // sense byte 2 bit 7
        public bool Eom { get; init; } // sense byte 2 bit 6 (built-in EW *or* hard EOM)
        public bool Ili { get; init; } // sense byte 2 bit 5
        public byte SenseKey { get; init; }
        public byte Asc { get; init; }
        public byte Ascq { get; init; }
        public uint Information { get; init; } // fixed-format INFORMATION (residual)
        public uint DataTransferLength { get; init; } // as reported back by the port driver

        public bool IsGood => TransportOk && ScsiStatus == c_scsiStatusGood;
        public bool IsCheckCondition => TransportOk && ScsiStatus == c_scsiStatusCheckCondition;

        /*
        /// <summary>
        /// Programmable Early Warning: data accepted, drive reports the configured PEW trip
        /// point via ASC/ASCQ 00/07. The EOM bit is NOT set (that is the built-in EW). LTO-5+.
        /// </summary>
        public bool IsProgrammableEarlyWarning =>
            IsCheckCondition && !Eom &&
            Asc == c_ascNoAdditionalSense && Ascq == c_ascqProgrammableEw;

        /// <summary>Built-in early warning: data accepted, drive says "entering the EW zone".</summary>
        public bool IsEarlyWarning =>
            IsCheckCondition && Eom &&
            (SenseKey == c_senseKeyNoSense || SenseKey == c_senseKeyRecoveredError) &&
            !(Asc == c_ascNoAdditionalSense && Ascq == c_ascqEndOfPartition);   // NOT the hard-EOM ASC/ASCQ

        /// <summary>Physical end of medium/partition: data NOT written.</summary>
        public bool IsPhysicalEom =>
            IsCheckCondition && Eom &&
            (SenseKey == c_senseKeyVolumeOverflow || (Asc == c_ascNoAdditionalSense && Ascq == c_ascqEndOfPartition));
        */

        /// <summary>
        /// Programmable Early Warning: drive reports the configured PEW trip point via
        /// ASC/ASCQ 00/07, sense key NO SENSE. The EOM bit is set (SSC-4/5) just as for the
        /// built-in EW below, so ASC/ASCQ 00/07 — unique to PEW — is the key we discriminate on.
        /// Closer to BOP than EW. Requires PEWS support (LTO-5+, some firmware-updated LTO-4).
        /// </summary>
        public bool IsProgrammableEarlyWarning =>
            IsCheckCondition &&
            Asc == c_ascNoAdditionalSense && Ascq == c_ascqProgrammableEw;

        /// <summary>
        /// Built-in Early Warning: a write COMPLETED in the early-warning area — data WAS
        /// accepted. The EOM bit is set and the sense key is NOT VOLUME OVERFLOW.
        /// <para>
        /// IMPORTANT: on LTO the ASC/ASCQ is 00/02 (END-OF-PARTITION) for BOTH early warning
        /// AND hard EOM; only the SENSE KEY distinguishes them (NO SENSE ⇒ EW/data written,
        /// VOLUME OVERFLOW ⇒ hard EOM/data rejected). Do not use ASC/ASCQ to tell them apart.
        /// </para>
        /// </summary>
        public bool IsEarlyWarning =>
            IsCheckCondition && Eom &&
            SenseKey != c_senseKeyVolumeOverflow &&
            !IsProgrammableEarlyWarning;

        /// <summary>Hard physical EOM: data NOT written. Signalled by VOLUME OVERFLOW sense key.</summary>
        public bool IsPhysicalEom =>
            IsCheckCondition && Eom &&
            SenseKey == c_senseKeyVolumeOverflow;
    }

    #endregion

    #region *** SPTD Core: SendScsiCommandDirect ***

    /// <summary>
    /// Sends a SCSI command via <c>IOCTL_SCSI_PASS_THROUGH_DIRECT</c>.
    /// <para>
    /// Unlike <see cref="SendScsiCommand"/> (which appends the payload after the sense
    /// area in one buffered block), the payload here lives in its own pinned buffer
    /// referenced by <c>DataBuffer</c>. The control buffer passed to DeviceIoControl is
    /// <c>[SCSI_PASS_THROUGH_DIRECT][sense]</c> and is <c>stackalloc</c>'d (no per-call heap allocation).
    /// </para>
    /// <para>
    /// <b>Adaptive alignment:</b> the caller's buffer is pinned and its address inspected. When it is
    /// already page-aligned (e.g. a <see cref="TapeWriteBuffer"/> POH window) the data is DMA'd DIRECTLY
    /// with no copy; otherwise it is copied once into the reusable page-aligned native scratch. This makes
    /// large transfers succeed regardless of the caller's alignment while giving aligned callers the
    /// zero-copy fast path — with no flag crossing the API.
    /// </para>
    /// <para>
    /// Sense is decoded on EVERY successful transport, including CHECK CONDITION — that is
    /// precisely how Early Warning is caught. This method does NOT set the backend error
    /// state; the caller decides what a given sense condition means (EW is not an error).
    /// </para>
    /// </summary>
    /// <param name="cdb">Command Descriptor Block (up to 16 bytes).</param>
    /// <param name="dataBuffer">
    /// For data-out commands: the payload to send. For data-in commands: receives the data.
    /// Pass an empty span for no-data commands.
    /// </param>
    /// <param name="dataIn"><see langword="true"/> for READ direction (device → host); <see langword="false"/> for WRITE/no-data.</param>
    /// <param name="timeoutSeconds">SCSI command timeout passed to the driver.</param>
    private unsafe ScsiDirectOutcome SendScsiCommandDirect(
        Span<byte> cdb,
        Span<byte> dataBuffer,
        bool dataIn,
        uint timeoutSeconds = c_sptiDefaultTimeoutSec)
    {
        int sptdSize = sizeof(SCSI_PASS_THROUGH_DIRECT);
        int ctrlSize = sptdSize + c_senseBufferSize;

        // Control block (SPTD + sense) is tiny (~76 bytes) — stackalloc it to avoid a per-command
        //  heap allocation on the hot write path.
        Span<byte> ctrl = stackalloc byte[ctrlSize];

        fixed (byte* pCtrl = ctrl)
        fixed (byte* pManaged = dataBuffer)   // null when dataBuffer is empty; pins the POH window in place
        {
            // Choose the DMA source. A page-aligned payload is used in place (zero copy); a misaligned
            //  one is copied once into the reusable page-aligned scratch. The driver always receives a
            //  page-aligned DataBuffer either way, so a full-budget chunk never over-runs the SG list.
            byte* pData = pManaged;
            bool needCopy = dataBuffer.Length > 0 && ((nint)pManaged & (c_pageSize - 1)) != 0;
            if (needCopy)
            {
                byte* scratch = EnsureAlignedScratch(dataBuffer.Length);
                if (!dataIn)
                    dataBuffer.CopyTo(new Span<byte>(scratch, dataBuffer.Length)); // managed -> aligned
                pData = scratch;
            }

            var spt = (SCSI_PASS_THROUGH_DIRECT*)pCtrl;
            spt->Length = (ushort)sptdSize;
            spt->CdbLength = (byte)cdb.Length;
            spt->SenseInfoLength = (byte)c_senseBufferSize;
            spt->DataIn = dataIn ? c_scsiDataIn : c_scsiDataOut;
            spt->DataTransferLength = (uint)dataBuffer.Length;
            spt->TimeOutValue = timeoutSeconds;
            spt->DataBuffer = dataBuffer.Length > 0 ? pData : null;
            spt->SenseInfoOffset = (uint)sptdSize;

            for (int i = 0; i < cdb.Length; i++)
                spt->Cdb[i] = cdb[i];

            bool ok = PInvoke.DeviceIoControl(
                new HANDLE(m_driveHandle.DangerousGetHandle()),
                c_ioctlScsiPassThroughDirect,
                pCtrl, (uint)ctrlSize,
                pCtrl, (uint)ctrlSize,
                null, null);

            if (!ok)
            {
                SetErrorFromPInvoke();
                m_logger.LogDebug("{Prefix}: SPTD DeviceIoControl failed (transport){Copied}",
                    LogPrefix, needCopy ? " [copied]" : "");
                return new ScsiDirectOutcome { TransportOk = false };
            }

            ScsiDirectOutcome outcome =
                DecodeSptdSense(pCtrl, sptdSize, spt->ScsiStatus, spt->DataTransferLength, "SPTD");

            // Data-in via scratch: copy the result back into the caller's (misaligned) span.
            if (needCopy && dataIn && dataBuffer.Length > 0 && outcome.TransportOk)
                new Span<byte>(pData, dataBuffer.Length).CopyTo(dataBuffer);

            return outcome;
        }
    }

    #endregion

    #region *** SPTD Medium Presence: TEST UNIT READY ***

    // TEST UNIT READY completes instantly (no motion), so a short timeout suffices.
    private const uint c_testUnitReadyTimeoutSec = 10;

    /// <summary>
    /// <see langword="true"/> when the sense data means "no cartridge in the drive": NOT READY with
    /// ASC 3A and ASCQ 00 (not present), 01 (tray closed) or 02 (tray open).
    /// <para>
    /// ASCQ 03 (LOADABLE) and 04 (AUXILIARY MEMORY ACCESSIBLE) are deliberately excluded: they can
    /// describe a cartridge sitting unthreaded in the drive, which a LOAD may still pull in.
    /// </para>
    /// </summary>
    internal static bool IsMediumNotPresentSense(byte senseKey, byte asc, byte ascq) =>
        senseKey == c_senseKeyNotReady && asc == c_ascMediumNotPresent &&
        ascq <= c_ascqMediumNotPresentTrayOpen;

    /// <summary>
    /// Asks the drive directly (SCSI <c>TEST UNIT READY</c> via SPTD) whether a cartridge is present.
    /// <para>
    /// Windows folds "medium not present" (sense 02/3A) into <c>ERROR_NOT_READY</c> — the same code
    /// as "becoming ready" — so the Win32 error alone cannot tell a load in progress from an empty
    /// drive. The sense data can.
    /// </para>
    /// <para>
    /// Answers <see langword="true"/> ONLY on a definitive "medium not present" sense; every other
    /// outcome (GOOD, becoming ready, unit attention, transport failure, non-SCSI driver) answers
    /// <see langword="false"/> = "not known to be absent", so callers keep their former behavior.
    /// The backend error state is preserved.
    /// </para>
    /// </summary>
    private bool IsMediumNotPresent()
    {
        if (m_driveHandle.IsInvalid || m_driveHandle.IsClosed)
            return false;

        WIN32_ERROR savedError = OwnErrorWin32;
        string savedMessage = OwnErrorMessage;

        Span<byte> cdb = stackalloc byte[6]; // TEST UNIT READY: opcode 0x00, all other bytes zero
        cdb[0] = c_scsiOpTestUnitReady;
        ScsiDirectOutcome outcome = SendScsiCommandDirect(cdb, Span<byte>.Empty, dataIn: false,
            c_testUnitReadyTimeoutSec);

        // SendScsiCommandDirect sets the error state on a transport failure — restore the caller's
        if (savedError == WIN32_ERROR.NO_ERROR)
            ResetError();
        else
            SetError(savedError, savedMessage);

        bool notPresent = outcome.IsCheckCondition && outcome.SenseValid &&
            IsMediumNotPresentSense(outcome.SenseKey, outcome.Asc, outcome.Ascq);

        m_logger.LogTrace("{Prefix}: TEST UNIT READY: transport {Transport}, status 0x{Status:X2}, " +
            "key=0x{Key:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2} \u2192 medium {Presence}",
            LogPrefix, outcome.TransportOk ? "ok" : "failed", outcome.ScsiStatus,
            outcome.SenseKey, outcome.Asc, outcome.Ascq, notPresent ? "NOT present" : "not known absent");

        return notPresent;
    }

    #endregion

    #region *** SPTD Write: ScsiWriteDirect ***

    /// <summary>
    /// Writes data via SCSI <c>WRITE(6)</c> using SPTD, surfacing the Programmable-Early-Warning,
    /// built-in Early-Warning, and physical-EOM conditions that <see cref="TapeDriveWin32Backend.Write"/>
    /// (WriteFile) hides.
    /// <para>
    /// Block mode is chosen automatically from the current media <see cref="BlockSize"/>:
    /// a non-zero block size selects <b>fixed-block</b> mode (FIXED=1, transfer length in
    /// blocks); a zero block size selects <b>variable-block</b> mode (FIXED=0, transfer
    /// length in bytes). Pass <paramref name="forceVariable"/> to force the variable path.
    /// </para>
    /// <para>
    /// <b>Chunking:</b> a single SPTD command cannot exceed the adapter's per-SRB ceiling
    /// (<see cref="MaxScsiDirectTransfer"/>, typically ~1 MB). In fixed-block mode this method
    /// therefore CHUNKS <paramref name="count"/> into back-to-back <c>WRITE(6)</c> commands, each
    /// carrying the largest whole number of blocks that fits one SRB — so the caller may pass any
    /// length that is a multiple of the block size (e.g. 16 MB). In variable-block mode the whole
    /// buffer is one logical block and cannot be split; it must fit within one SRB or the write is
    /// refused with <c>ERROR_INSUFFICIENT_BUFFER</c>.
    /// </para>
    /// <para>
    /// Each chunk is transported by <see cref="SendScsiCommandDirect"/>, which auto-detects buffer
    /// alignment: a page-aligned payload is DMA'd with no copy, a misaligned one is copied into the
    /// page-aligned scratch. Callers wanting the zero-copy fast path should supply a
    /// <see cref="TapeWriteBuffer"/>-backed, page-aligned array.
    /// </para>
    /// </summary>
    /// <param name="buffer">Source buffer.</param>
    /// <param name="offset">Offset into <paramref name="buffer"/>.</param>
    /// <param name="count">
    /// Byte count to write. In fixed-block mode this must be a whole multiple of the current
    /// <see cref="BlockSize"/>; it may exceed one SRB and will be chunked automatically.
    /// </param>
    /// <param name="tapemark"><see langword="true"/> if a filemark condition was reported.</param>
    /// <param name="programmableEarlyWarning">
    /// <see langword="true"/> if the drive reported Programmable Early Warning (the earlier, host-configured
    /// trip point). The data up to the return value WAS written. LTO-5+ only; requires a PEWS to have
    /// been set. Not an error.
    /// </param>
    /// <param name="earlyWarning">
    /// <see langword="true"/> if the drive reported built-in Early Warning. The data up to the return value WAS
    /// written; this is the cue to stop accepting new payload and switch to TOC / volume-spanning
    /// wrap-up. Not an error.
    /// </param>
    /// <param name="eom"><see langword="true"/> on hard physical EOM. The last chunk's data was NOT written.</param>
    /// <param name="forceVariable">Force variable-block mode regardless of <see cref="BlockSize"/>.</param>
    /// <returns>The total number of payload bytes the drive accepted across all chunks.</returns>
    internal int ScsiWriteDirect(
        byte[] buffer, int offset, int count,
        out bool tapemark, out bool programmableEarlyWarning, out bool earlyWarning, out bool eom,
        bool forceVariable = false)
    {
        programmableEarlyWarning = false;
        earlyWarning = false;
        eom = false;
        tapemark = false;

#if TEST_HOOKS
        if (SimulateIOFailures.ShouldFailNow())
        {
            SetError(WIN32_ERROR.ERROR_IO_DEVICE);
            m_logger.LogWarning("{Prefix}: SIMULATED SPTD write failure (counter {Counter})",
                LogPrefix, SimulateIOFailures.Counter);
            return 0;
        }
#endif

        if (count <= 0)
        {
            ResetError();
            return 0;
        }

        uint blockSize = BlockSize;                 // 0 => drive is in variable-block mode
        bool fixedBlock = !forceVariable && blockSize > 0;

        if (fixedBlock && (count % blockSize) != 0)
        {
            SetError(WIN32_ERROR.ERROR_INVALID_PARAMETER);
            m_logger.LogError(
                "{Prefix}: fixed-block SPTD write count {Count} not a multiple of block size {Bs}",
                LogPrefix, count, blockSize);
            return 0;
        }

        // One SPTD command cannot exceed the adapter's per-SRB ceiling. The transport always presents a
        //  page-aligned DataBuffer (either the caller's aligned window or the aligned scratch), so a
        //  full-budget chunk occupies at most MaximumPhysicalPages fragments — no headroom needed.
        //  Also honor the WRITE(6) 24-bit length field.
        uint effectiveMax = MaxScsiDirectTransfer;

        // Compute the per-command chunk size (bytes).
        int chunkBytes;
        if (fixedBlock)
        {
            uint blocksPerChunk = Math.Min(effectiveMax / blockSize, c_write6MaxTransferLength);
            if (blocksPerChunk == 0)
            {
                // A single tape block is larger than one SRB — cannot be split across WRITE commands.
                SetError(WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER);
                m_logger.LogError(
                    "{Prefix}: block size {Bs} exceeds adapter single-SRB limit {Max} bytes " +
                    "(MaximumTransferLength={MTL}, MaximumPhysicalPages={MPP}). Lower the block size or use WriteFile.",
                    LogPrefix, blockSize, effectiveMax, m_maxTransferLength, m_maxPhysicalPages);
                return 0;
            }
            chunkBytes = (int)(blocksPerChunk * blockSize);
        }
        else
        {
            // Variable-block: the entire buffer is ONE block and cannot be split across commands.
            uint maxBytes = Math.Min(effectiveMax, c_write6MaxTransferLength);
            if ((uint)count > maxBytes)
            {
                SetError(WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER);
                m_logger.LogError(
                    "{Prefix}: variable-block SPTD write of {Count} bytes exceeds adapter single-SRB limit {Max} bytes " +
                    "(MaximumTransferLength={MTL}, MaximumPhysicalPages={MPP}). Lower the block size or use WriteFile.",
                    LogPrefix, count, maxBytes, m_maxTransferLength, m_maxPhysicalPages);
                return 0;
            }
            chunkBytes = count;
        }

        int totalWritten = 0;
        int pos = offset;
        int remaining = count;
        bool earlyWarningReported = false;
        bool programmableEarlyWarningReported = false;

        while (remaining > 0)
        {
            int thisCount = Math.Min(remaining, chunkBytes);

            ScsiDirectOutcome r = WriteScsiChunk(buffer, pos, thisCount, fixedBlock, blockSize);

            if (!r.TransportOk)
            {
                // SetErrorFromPInvoke already called inside the transport helper.
                //  Prior chunks are physically on tape — report what we accepted so far.
                LogErrorAsDebug("ScsiWriteDirect transport failure");
                return totalWritten;
            }

            // GOOD: whole chunk written — advance and continue.
            if (r.IsGood)
            {
                totalWritten += thisCount;
                pos += thisCount;
                remaining -= thisCount;
                continue;
            }

            // Non-GOOD CHECK CONDITION: for PEW/EW/EOM the residual tells how much of THIS chunk
            //  the drive accepted. Account it, then stop (the caller wraps up).
            int acceptedInChunk = thisCount - ResidualToBytes(r.Information, fixedBlock, blockSize);
            if (acceptedInChunk < 0) acceptedInChunk = 0;
            if (acceptedInChunk > thisCount) acceptedInChunk = thisCount;

            // Programmable Early Warning: earlier, host-configured trip point. Data accepted;
            //  EOM bit set as for EW, so the ASC/ASCQ 00/07 is the only discriminator. Check this
            //  BEFORE the built-in EW so the two stay distinct.
            if (r.IsProgrammableEarlyWarning)
            {
                totalWritten += acceptedInChunk;
                if (!programmableEarlyWarningReported)
                {
                    programmableEarlyWarning = true;
                    ResetError(); // PEW is not an error

                    if (m_traceOnce.ThisLine().TryEnter())
                        m_logger.LogInformation(
                            "{Prefix}: PROGRAMMABLE EARLY WARNING on write (accepted {Written} of {Count} bytes)",
                            LogPrefix, totalWritten, count);
                    
                    programmableEarlyWarningReported = true;
                }

                if (acceptedInChunk == thisCount)
                {
                    // things still going on ok, let's continue writing out
                    pos += thisCount;
                    remaining -= thisCount;
                    continue;
                }

                // For some reason, PEW caused a shorter write-out. Let's report to the caller
                return totalWritten;
            }

            // Built-in Early Warning: data accepted; caller should wrap up.
            if (r.IsEarlyWarning)
            {
                totalWritten += acceptedInChunk;
                if (!earlyWarningReported)
                {
                    earlyWarning = true;
                    ResetError(); // EW is not an error

                    if (m_traceOnce.ThisLine().TryEnter())
                        m_logger.LogInformation(
                            "{Prefix}: EARLY WARNING on write (accepted {Written} of {Count} bytes) — approaching end of partition",
                            LogPrefix, totalWritten, count);
                    
                    earlyWarningReported = true;
                }

                if (acceptedInChunk == thisCount)
                {
                    // things still going on ok, let's continue writing out
                    pos += thisCount;
                    remaining -= thisCount;
                    continue;
                }

                // For some reason, EW caused a shorter write-out. Let's report to the caller
                return totalWritten;
            }

            // Hard physical EOM: this chunk's data was NOT written.
            if (r.IsPhysicalEom)
            {
                totalWritten += acceptedInChunk;
                eom = true;
                SetError(WIN32_ERROR.ERROR_END_OF_MEDIA);
                LogErrorAsTrace("ScsiWriteDirect hit physical EOM");
                return totalWritten;
            }

            // Filemark (unusual on a write, but surface it).
            if (r.Filemark)
            {
                tapemark = true;
                LogErrorAsTrace("ScsiWriteDirect encountered filemark");
            }

            // Any other CHECK CONDITION is a genuine failure. Prior chunks are on tape.
            SetError(WIN32_ERROR.ERROR_IO_DEVICE);
            m_logger.LogDebug(
                "{Prefix}: ScsiWriteDirect failed key=0x{Key:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2}",
                LogPrefix, r.SenseKey, r.Asc, r.Ascq);
            return totalWritten;
        }

        // All chunks written cleanly.
        ResetError();
        return totalWritten;
    }

    /// <summary>
    /// Issues ONE SCSI <c>WRITE(6)</c> command for the given slice and returns the decoded outcome.
    /// The slice must already fit within one SRB (the caller sizes chunks via
    /// <see cref="MaxScsiDirectTransfer"/>). No error state is set here — the caller interprets the
    /// outcome so that chunk accounting (residual, EW/PEW/EOM latching) stays in one place.
    /// </summary>
    private ScsiDirectOutcome WriteScsiChunk(
        byte[] buffer, int offset, int count, bool fixedBlock, uint blockSize)
    {
        uint xferLen;
        byte flags;

        if (fixedBlock)
        {
            xferLen = (uint)(count / blockSize);    // blocks
            flags = c_write6FixedBit;               // FIXED = 1
        }
        else
        {
            xferLen = (uint)count;                  // bytes
            flags = 0x00;                           // FIXED = 0 (variable-block, one block == whole buffer)
        }

        // xferLen is guaranteed within the WRITE(6) 24-bit field by the chunk sizing in the caller.
#pragma warning disable IDE0302 // Simplify collection initialization -- for explicity
        Span<byte> cdb = stackalloc byte[6];
#pragma warning restore IDE0302 // Simplify collection initialization
        cdb[0] = c_scsiOpWrite6;
        cdb[1] = flags;
        cdb[2] = (byte)((xferLen >> 16) & 0xFF);
        cdb[3] = (byte)((xferLen >> 8) & 0xFF);
        cdb[4] = (byte)(xferLen & 0xFF);
        cdb[5] = 0x00; // CONTROL

        // The transport auto-detects page alignment: a POH-backed aligned slice is DMA'd directly,
        //  otherwise it is copied into the page-aligned scratch.
        Span<byte> payload = buffer.AsSpan(offset, count);
        return SendScsiCommandDirect(cdb, payload, dataIn: false);
    }

    /// <summary>
    /// Convenience wrapper matching the <see cref="TapeDriveWin32Backend.Write"/> override shape,
    /// so a caller can swap WriteFile for SPTD writes with minimal churn. Both early-warning kinds
    /// are surfaced through dedicated out flags; a hard EOM surfaces through <paramref name="eom"/>.
    /// Supply a <see cref="TapeWriteBuffer"/>-backed, page-aligned array for the zero-copy fast path.
    /// </summary>
    public int WriteDirect(byte[] buffer, int offset, int count,
        out bool tapemark, out bool programmableEarlyWarning, out bool earlyWarning, out bool eom)
    {
        int written = ScsiWriteDirect(buffer, offset, count,
            out tapemark, out programmableEarlyWarning, out earlyWarning, out eom,
            forceVariable: false);
        return written;
    }

    /// <summary>
    /// Converts the fixed-format INFORMATION residual to bytes.
    /// In fixed-block mode INFORMATION is a residual in BLOCKS; in variable-block mode it is
    /// a residual in BYTES. For a plain WRITE it is (requested − actual) and non-negative here.
    /// </summary>
    private static int ResidualToBytes(uint information, bool fixedBlock, uint blockSize) =>
        fixedBlock ? (int)information * (int)(blockSize > 0 ? blockSize : 1u)
                   : (int)information;

    #endregion

    #region *** SPTD Write Tapemarks ***

    /*
    /// <summary>
    /// Writes <paramref name="count"/> filemarks via SCSI <c>WRITE FILEMARKS(6)</c> (opcode 0x10)
    /// using SPTD, so the final TOC / flush logic never has to bounce back through tape.sys.
    /// Early Warning while writing filemarks is treated as success (marks were written).
    /// </summary>
    /// <param name="count">Number of filemarks to write.</param>
    /// <param name="immediate">
    /// When <see langword="true"/>, sets the IMMED bit and returns as soon as the command is accepted
    /// (caller must poll). When <see langword="false"/> (default), waits for physical completion.
    /// </param>
    /// <param name="earlyWarning">Set to <see langword="true"/> if the drive reported (any) Early Warning.</param>
    internal bool ScsiWriteFilemarksDirect(int count, bool immediate, out bool earlyWarning)
    {
        earlyWarning = false;

#pragma warning disable IDE0302 // Simplify collection initialization -- for explicity
        Span<byte> cdb = stackalloc byte[6];
#pragma warning restore IDE0302 // Simplify collection initialization
        cdb[0] = c_scsiOpWriteFilemarks6;
        cdb[1] = immediate ? (byte)0x01 : (byte)0x00; // IMMED bit
        cdb[2] = (byte)((count >> 16) & 0xFF);
        cdb[3] = (byte)((count >> 8) & 0xFF);
        cdb[4] = (byte)(count & 0xFF);
        cdb[5] = 0x00; // CONTROL

        ScsiDirectOutcome r = SendScsiCommandDirect(cdb, [], dataIn: false);

        if (!r.TransportOk)
        {
            LogErrorAsDebug("ScsiWriteFilemarksDirect transport failure");
            return false;
        }

        if (r.IsGood)
        {
            ResetError();
            return true;
        }

        if (r.IsProgrammableEarlyWarning || r.IsEarlyWarning)
        {
            earlyWarning = true;
            ResetError(); // PEW / EW aren't an error

            if (m_traceOnce.ThisLine().TryEnter())
                m_logger.LogInformation("{Prefix}: EARLY WARNING while writing filemarks", LogPrefix);
            return true;
        }

        SetError(WIN32_ERROR.ERROR_IO_DEVICE);
        m_logger.LogDebug(
            "{Prefix}: WRITE FILEMARKS(6) failed key=0x{Key:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2}",
            LogPrefix, r.SenseKey, r.Asc, r.Ascq);
        return false;
    }
    */

    /// <summary>
    /// Writes <paramref name="count"/> tape marks via SCSI <c>WRITE FILEMARKS(6)</c> (opcode 0x10) using
    /// SPTD. The <c>WSMK</c> bit (byte 1, bit 1) selects SETMARKS when <paramref name="setmarks"/> is true,
    /// else filemarks — so a single command covers both, with identical EW/EOM sense handling and without
    /// bouncing through the tape class driver (whose WriteTapemark spuriously returns EOM inside the
    /// early-warning zone on LTO/AIT/DAT). Early Warning is treated as SUCCESS (the marks WERE written).
    /// <para>
    /// <remarks>
    /// Setmarks must only be requested on drives that actually support them (AIT/DAT etc.); LTO/DLT are
    /// filemark-only. <see cref="TapeNavigator"/> already gates this via
    /// <c><see cref="TapeNavigator.UseSmks"/> &amp;&amp; <see cref="TapeDrive.SupportsSetmarks"/></c>,
    /// so by the time a setmark reaches here the drive supports it. A drive that nonetheless rejects WSMK
    /// answers CHECK CONDITION (INVALID FIELD IN CDB) and surfaces as a normal failure.
    /// </remarks>
    /// </para>
    /// </summary>
    /// <param name="setmarks"><see langword="true"/> to write setmarks; <see langword="false"/> to write filemarks.</param>
    /// <param name="count">Number of tape marks to write.</param>
    /// <param name="immediate">
    /// When <see langword="true"/>, sets the IMMED bit and returns as soon as the command is accepted
    /// (caller must poll). When <see langword="false"/> (default), waits for physical completion.
    /// </param>
    /// <param name="programmableEarlyWarning">Set to <see langword="true"/> if the drive reported the
    ///  Programmable Early Warning (ASC/ASCQ 00/07).</param>
    /// <param name="earlyWarning">Set to <see langword="true"/> if the drive reported the built-in
    ///  (physical) Early Warning. Never set for a PEW — the two are reported separately, exactly like
    ///  <see cref="ScsiWriteDirect"/>, so a PEW cannot be mistaken for the physical EW landmark.</param>
    internal bool ScsiWriteTapemarksDirect(bool setmarks, int count, bool immediate,
        out bool programmableEarlyWarning, out bool earlyWarning)
    {
        programmableEarlyWarning = false;
        earlyWarning = false;

#pragma warning disable IDE0302 // Simplify collection initialization -- for explicity
        Span<byte> cdb = stackalloc byte[6];
#pragma warning restore IDE0302 // Simplify collection initialization
        cdb[0] = c_scsiOpWriteFilemarks6;
        cdb[1] = (byte)((setmarks ? 0x02 : 0x00) | (immediate ? 0x01 : 0x00)); // WSMK | IMMED
        cdb[2] = (byte)((count >> 16) & 0xFF);
        cdb[3] = (byte)((count >> 8) & 0xFF);
        cdb[4] = (byte)(count & 0xFF);
        cdb[5] = 0x00; // CONTROL

        ScsiDirectOutcome r = SendScsiCommandDirect(cdb, [], dataIn: false);

        if (!r.TransportOk)
        {
            LogErrorAsDebug("ScsiWriteTapemarksDirect transport failure");
            return false;
        }

        if (r.IsGood)
        {
            ResetError();
            return true;
        }

        // Check PEW BEFORE the built-in EW so the two stay distinct (IsEarlyWarning already excludes
        //  00/07, but the order documents the intent)
        if (r.IsProgrammableEarlyWarning)
        {
            programmableEarlyWarning = true;
            ResetError(); // PEW isn't an error — the mark(s) were written

            if (m_traceOnce.ThisLine().TryEnter())
                m_logger.LogInformation("{Prefix}: PROGRAMMABLE EARLY WARNING while writing {Mark}s",
                    LogPrefix, setmarks ? "setmark" : "filemark");
            return true;
        }

        if (r.IsEarlyWarning)
        {
            earlyWarning = true;
            ResetError(); // EW isn't an error — the mark(s) were written

            if (m_traceOnce.ThisLine().TryEnter())
                m_logger.LogInformation("{Prefix}: EARLY WARNING while writing {Mark}s",
                    LogPrefix, setmarks ? "setmark" : "filemark");
            return true;
        }

        SetError(WIN32_ERROR.ERROR_IO_DEVICE);
        m_logger.LogDebug(
            "{Prefix}: WRITE {Mark}S(6) failed key=0x{Key:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2}",
            LogPrefix, setmarks ? "SETMARK" : "FILEMARK", r.SenseKey, r.Asc, r.Ascq);
        return false;
    }

    #endregion

    // =========================================================================
    //  PAGE-ALIGNED SPTD TRANSPORT
    //
    //  Fixes "SPTD writes fail above 64 KB". Root cause: IOCTL_SCSI_PASS_THROUGH_DIRECT
    //  hands the miniport the caller's data buffer directly (locked-down MDL). The transfer
    //  is bounded by the adapter's MaximumTransferLength and, crucially, its
    //  MaximumPhysicalPages (scatter/gather fragment count), and the buffer should be
    //  adapter/cache aligned. A pinned managed array is only 8-byte aligned, so a 64 KB
    //  payload spans 17 physical pages — exactly the common adapter SG limit — hence the
    //  64 KB cliff. WriteFile avoids this because the tape class driver builds a page-aligned
    //  MDL for the full transfer AND splits it into adapter-sized SRBs internally.
    //
    //  Fix: (1) probe adapter capabilities via IOCTL_STORAGE_QUERY_PROPERTY; (2) DMA directly
    //  from an already page-aligned caller buffer (a TapeWriteBuffer POH window) or, for a
    //  misaligned buffer, copy once through a reusable page-aligned native scratch; (3) CHUNK a
    //  large fixed-block write across multiple SRB-sized WRITE(6) commands in ScsiWriteDirect
    //  (a tape logical block itself cannot be split, so variable-block writes still must fit one SRB).
    // =========================================================================

    // =============================================================================
    //  IOCTL_STORAGE_QUERY_PROPERTY(StorageAdapterProperty):
    //
    //   IOCTL_SCSI_GET_CAPABILITIES is a SCSI port/miniport IOCTL intended for the
    //   adapter object (\\.\ScsiN:). The tape class driver (tape.sys) does NOT
    //   implement it on a \\.\TAPEn device handle, so DeviceIoControl returns
    //   ERROR_INVALID_FUNCTION — even though IOCTL_SCSI_PASS_THROUGH[_DIRECT] works
    //   (those ARE forwarded by the class driver).
    //
    //   IOCTL_STORAGE_QUERY_PROPERTY(StorageAdapterProperty) is the Storport-friendly
    //   replacement: it IS forwarded by the class driver, works on the existing tape
    //   handle, and returns MaximumTransferLength / MaximumPhysicalPages / AlignmentMask
    //   in STORAGE_ADAPTER_DESCRIPTOR.
    // =============================================================================

    #region *** GET CAPABILITIES structures & constants ***

    private static readonly int c_pageSize = Environment.SystemPageSize;

    // CTL_CODE(IOCTL_STORAGE_BASE=0x2D, 0x0500, METHOD_BUFFERED, FILE_ANY_ACCESS) = 0x002D1400
    private const uint c_ioctlStorageQueryProperty = 0x002D1400u;

    // STORAGE_PROPERTY_ID
    private const uint c_storageAdapterProperty = 1;   // StorageAdapterProperty
    // STORAGE_QUERY_TYPE
    private const uint c_propertyStandardQuery = 0;   // PropertyStandardQuery

    // Input: STORAGE_PROPERTY_QUERY { PropertyId; QueryType; AdditionalParameters[1] }.
    //  12 bytes is the canonical marshalled size (2 x uint + 1 byte, padded to 4).
    private const int c_storagePropertyQuerySize = 12;

    // Field byte-offsets within STORAGE_ADAPTER_DESCRIPTOR. The leading five DWORDs
    //  are naturally aligned, so reading them positionally is safe across Win8+
    //  additions (SrbType/AddressType) that only append fields at the end.
    //   0: Version (DWORD)
    //   4: Size (DWORD)
    //   8: MaximumTransferLength (DWORD)
    //  12: MaximumPhysicalPages (DWORD)
    //  16: AlignmentMask (DWORD)
    private const int c_adapterDescMaxTransferOffset = 8;
    private const int c_adapterDescMaxPagesOffset = 12;
    private const int c_adapterDescAlignMaskOffset = 16;

    // Generous output buffer for STORAGE_ADAPTER_DESCRIPTOR (real size ~28-40 bytes).
    private const int c_adapterDescAllocLen = 128;

    // Cached adapter capabilities (probed lazily, once per open handle).
    private uint m_maxTransferLength;   // 0 = not yet probed
    private uint m_maxPhysicalPages;
    private uint m_alignmentMask;

    // Reusable page-aligned scratch for MISALIGNED SPTD payloads (aligned callers skip this entirely).
    //  Allocated on demand, grown as needed.
    //  IMPORTANT: call FreeAlignedScratch() from your existing Close(), and reset
    //  m_maxTransferLength = 0 there too so capabilities are re-probed on the next Open().
    private nint m_alignedScratch;      // native, page-aligned
    private int m_alignedScratchSize;

    #endregion

    #region *** Capability probe ***

    /// <summary>
    /// Queries and caches the adapter's transfer limits via
    /// <c>IOCTL_STORAGE_QUERY_PROPERTY(StorageAdapterProperty)</c>. Safe to call repeatedly;
    /// the actual IOCTL runs only once per open handle.
    /// <para>
    /// We use the storage-property IOCTL rather than <c>IOCTL_SCSI_GET_CAPABILITIES</c> because the
    /// latter is a port/miniport IOCTL that the tape class driver does not implement on a
    /// <c>\\.\TAPEn</c> handle (it returns ERROR_INVALID_FUNCTION). The storage-property query is
    /// forwarded by the class driver and returns the same MaximumTransferLength / MaximumPhysicalPages
    /// / AlignmentMask fields.
    /// </para>
    /// Returns false (and installs conservative fallbacks) if the adapter does not answer.
    /// </summary>
    internal unsafe bool EnsureScsiCapabilities()
    {
        if (m_maxTransferLength != 0)
            return true; // already probed

        Span<byte> input = stackalloc byte[c_storagePropertyQuerySize];
        Span<byte> output = stackalloc byte[c_adapterDescAllocLen];

        // STORAGE_PROPERTY_QUERY: PropertyId = StorageAdapterProperty, QueryType = PropertyStandardQuery.
        BitConverter.TryWriteBytes(input[0..], c_storageAdapterProperty);
        BitConverter.TryWriteBytes(input[4..], c_propertyStandardQuery);
        // bytes 8-11 (AdditionalParameters + padding) remain zero.

        uint bytesReturned;
        bool ok;

        fixed (byte* pIn = input)
        fixed (byte* pOut = output)
        {
            ok = PInvoke.DeviceIoControl(
                new HANDLE(m_driveHandle.DangerousGetHandle()),
                c_ioctlStorageQueryProperty,
                pIn, (uint)input.Length,
                pOut, (uint)output.Length,
                &bytesReturned, null);
        }

        if (!ok || bytesReturned < c_adapterDescAlignMaskOffset + sizeof(uint))
        {
            if (!ok)
                SetErrorFromPInvoke();
            else
                SetError(WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER);

            // Conservative fallbacks: 64 KB transfer, 17 SG entries, no special alignment.
            m_maxTransferLength = 0x10000;
            m_maxPhysicalPages = 17;
            m_alignmentMask = 0;
            m_logger.LogWarning(
                "{Prefix}: IOCTL_STORAGE_QUERY_PROPERTY(adapter) failed — using conservative limits " +
                "(maxTransfer={Max}, maxPages={Pages})",
                LogPrefix, m_maxTransferLength, m_maxPhysicalPages);
            return false;
        }

        m_maxTransferLength = BitConverter.ToUInt32(output[c_adapterDescMaxTransferOffset..]);
        m_maxPhysicalPages = BitConverter.ToUInt32(output[c_adapterDescMaxPagesOffset..]);
        m_alignmentMask = BitConverter.ToUInt32(output[c_adapterDescAlignMaskOffset..]);

        // Defensive: a broken descriptor (all zero) would make MaxScsiDirectTransfer nonsensical.
        if (m_maxTransferLength == 0)
            m_maxTransferLength = 0x10000;
        if (m_maxPhysicalPages == 0)
            m_maxPhysicalPages = 17;

        m_logger.LogInformation(
            "{Prefix}: Adapter limits — MaximumTransferLength={Max} bytes, " +
            "MaximumPhysicalPages={Pages}, AlignmentMask=0x{Align:X}",
            LogPrefix, m_maxTransferLength, m_maxPhysicalPages, m_alignmentMask);

        ResetError();
        return true;
    }

    /// <summary>
    /// The largest single-SRB payload we can push through SPTD with a PAGE-ALIGNED buffer.
    /// With page alignment an N-byte transfer occupies ceil(N / PAGE) fragments, so the SG
    /// limit allows up to <c>MaximumPhysicalPages * PAGE</c> bytes; we also honor
    /// <c>MaximumTransferLength</c>. Large writes are chunked to this size by
    /// <see cref="ScsiWriteDirect"/>.
    /// </summary>
    internal uint MaxScsiDirectTransfer
    {
        get
        {
            EnsureScsiCapabilities();
            uint byPages = m_maxPhysicalPages > 0
                ? m_maxPhysicalPages * (uint)c_pageSize
                : 0x10000u;
            uint limit = m_maxTransferLength > 0
                ? Math.Min(m_maxTransferLength, byPages)
                : byPages;
            return limit;
        }
    }

    #endregion

    #region *** Page-aligned scratch management ***

    private unsafe byte* EnsureAlignedScratch(int size)
    {
        if (m_alignedScratch != 0 && m_alignedScratchSize >= size)
            return (byte*)m_alignedScratch;

        FreeAlignedScratch();

        // Round the allocation up to a whole page; AlignedAlloc guarantees page alignment,
        //  which minimizes physical-page fragmentation for the miniport's SG list.
        nuint alignment = (nuint)c_pageSize;
        nuint bytes = (nuint)((size + c_pageSize - 1) & ~(c_pageSize - 1));

        m_alignedScratch = (nint)NativeMemory.AlignedAlloc(bytes, alignment);
        m_alignedScratchSize = (int)bytes;
        return (byte*)m_alignedScratch;
    }

    /// <summary>Frees the aligned scratch buffer. Call this from your existing <c>Close()</c>.</summary>
    internal unsafe void FreeAlignedScratch()
    {
        if (m_alignedScratch != 0)
        {
            NativeMemory.AlignedFree((void*)m_alignedScratch);
            m_alignedScratch = 0;
            m_alignedScratchSize = 0;
        }
    }

    #endregion

    #region *** SPTD sense decode (shared) ***

    /// <summary>
    /// Decodes the fixed-format sense buffer that immediately follows the SPTD control block,
    /// building a <see cref="ScsiDirectOutcome"/>. Shared by all SPTD commands so
    /// EW / PEW / EOM detection stays identical everywhere.
    /// </summary>
    private unsafe ScsiDirectOutcome DecodeSptdSense(
        byte* pCtrl, int sptdSize, byte scsiStatus, uint dataTransferLength, string tag)
    {
        byte* pSense = pCtrl + sptdSize;
        byte responseCode = (byte)(pSense[0] & 0x7F);
        bool senseValid = responseCode is 0x70 or 0x71;

        var outcome = new ScsiDirectOutcome
        {
            TransportOk = true,
            ScsiStatus = scsiStatus,
            DataTransferLength = dataTransferLength,
            SenseValid = senseValid,
            Filemark = senseValid && (pSense[2] & 0x80) != 0,
            Eom = senseValid && (pSense[2] & 0x40) != 0,
            Ili = senseValid && (pSense[2] & 0x20) != 0,
            SenseKey = senseValid ? (byte)(pSense[2] & 0x0F) : (byte)0,
            Asc = senseValid ? pSense[12] : (byte)0,
            Ascq = senseValid ? pSense[13] : (byte)0,
            Information = senseValid
                ? ((uint)pSense[3] << 24) | ((uint)pSense[4] << 16) | ((uint)pSense[5] << 8) | pSense[6]
                : 0u,
        };

        if (outcome.IsCheckCondition && m_traceOnce.ThisLine().TryEnter())
        {
            m_logger.LogTrace(
                "{Prefix}: {Tag} CHECK CONDITION key=0x{Key:X2} ASC=0x{Asc:X2} ASCQ=0x{Ascq:X2} " +
                "FM={Fm} EOM={Eom} ILI={Ili} info={Info}",
                LogPrefix, tag, outcome.SenseKey, outcome.Asc, outcome.Ascq,
                outcome.Filemark, outcome.Eom, outcome.Ili, outcome.Information);
        }

        return outcome;
    }

    #endregion
}
