using System.Diagnostics;
using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.SystemServices;

namespace TapeLibNET.Drive;


/// <summary>
/// Win32 implementation of <see cref="TapeDriveBackend"/> using the Windows Media Backup API.
/// The only class in TapeLibNET that issues P/Invoke calls to the tape driver.
/// <para>
/// Handles hardware quirks discovered at runtime (e.g. DLT-V4 rejecting <c>bImmediate</c>,
/// DAT-320 premature polling completion) by caching per-opcode blocking-mode overrides.
/// </para>
/// </summary>
public partial class TapeDriveWin32Backend(ILoggerFactory loggerFactory) : TapeDriveBackend(loggerFactory)
{
    #region *** Private Fields ***

    private SafeFileHandle m_driveHandle = new();
    private uint m_driveNumber = 0;
    private TAPE_GET_DRIVE_PARAMETERS? m_driveParams = null;
    private TAPE_GET_MEDIA_PARAMETERS? m_mediaParams = null;

    // Runtime-detected opcodes that require blocking mode (bImmediate=false).
    // QUIRK: Some drives (e.g. DLT-V4) reject bImmediate=true for certain
    //  operations with ERROR_INVALID_FUNCTION. Discovered at runtime and
    //  cached for all subsequent calls until the drive is closed.
    private readonly HashSet<TAPE_POSITION_METHOD> m_blockingPositionOps = [];
    private readonly HashSet<PREPARE_TAPE_OPERATION> m_blockingPrepareOps = [];
    private readonly HashSet<TAPEMARK_TYPE> m_blockingTapemarkOps = [];

    // QUIRK DAT-320: GetTapePosition may return ERROR_INVALID_FUNCTION when
    //  called too soon after a bImmediate operation, even after polling reports
    //  completion. Detected on first occurrence and enables pre-yield + retry.
    private bool m_positionQueryNeedsRetry;

    // QUIRK DAT-320: SetTapePosition(bImmediate=true) for ANY operation may
    //  silently fail — the call returns NO_ERROR and GetTapeStatus polling
    //  completes, but the drive has not physically finished the operation.
    //  Observed with TAPE_REWIND (position stays at old block), partition
    //  switches (reads return wrong-partition data), and potentially any
    //  long-distance seek. The driver's bImmediate implementation appears
    //  fundamentally unreliable — it reports completion prematurely.
    //  Every immediate-mode SetTapePosition is verified via a raw
    //  GetTapePosition probe. On first verification failure, this flag
    //  flips to true and ALL future positioning uses bImmediate=false.
    private bool m_setPositionNeedsBlocking;

    private bool m_reportEw = false; // cached value of ReportEarlyWarning()

    // LTO generation detection (probed once in Open via ProbeForLtoInformation() SCSI INQUIRY).
    //  -1 = not yet probed / probe failed; 0 = not LTO; >= 1 = LTO generation.
    private int m_ltoGeneration = -1;
    private string m_ltoVendor = string.Empty;
    private string m_ltoProduct = string.Empty;
    private string m_ltoRevision = string.Empty;

    // LTO partition usage flag — set during Open via ProbeForLtoInformation(), cleared in LtoClose().
    private bool m_useLtoPartitions;

    // Does the drive answer LOG SENSE 0x31 at all? null = unprobed, true = works, false = unsupported.
    //  DRIVE-level capability, decoupled from RefreshMediaParams use — calibration may call it too.
    //  Reset in LtoClose (session), NOT in UnloadMedia.
    private bool? m_ltoCapacitySupported;
    // Does the drive support Programmable Early Warning (PEWS changeable)? null = unprobed.
    //  DRIVE-level capability, see ProbeProgrammableEarlyWarningSupport. Reset in LtoClose.
    private bool? m_pewsSupported;
    // Set once Capacity < Remaining (classic AIT transposition) OR Capacity collapses below the
    //  anchored physical max. Latches the correction schema on for the rest of the mount, so we
    //  never trust tape.sys's raw figures again on this cartridge. Reset in UnloadMedia + Close.
    private bool m_capacityQuirkDrive;
    // Largest credible physical capacity seen this mount (-1 = unset). Reset in UnloadMedia + Close.
    private long m_anchoredCapacity = -1;
    private const double c_capacityCollapseFactor = 0.5; // reject capacity below half the anchor

    // One-shot report latches for the LTO backend, keyed by call site and re-armed together in LtoClose().
    //  Collapses per-chunk write-flow tracing (SCSI sense, early warning, LOG SENSE) to one line per session.
    private readonly OnceLatchGroup m_traceOnce = new();

    #endregion

#if TEST_HOOKS
    #region *** Failure Simulation ***

    /// <summary>
    /// When enabled, simulates I/O failures in <see cref="Read"/> and <see cref="Write"/>
    /// by returning 0 bytes and setting <see cref="WIN32_ERROR.ERROR_IO_DEVICE"/>.
    /// </summary>
    public FailureSimulator SimulateIOFailures { get; } = new();

    /// <summary>
    /// When enabled, simulates timeout failures in <see cref="PollForCompletion"/>
    /// by returning <c>Helpers.WIN32_ERROR_WAIT_TIMEOUT</c> immediately
    /// instead of actually polling the drive.
    /// </summary>
    public FailureSimulator SimulateTimeoutFailures { get; } = new();

    #endregion
#endif

    #region *** Private Constants ***

    private const int c_maxRetries = 4;
    private const int c_retryDelayMs = 1000;

    private const int c_maxPollDelayMs = 1000;
    private const int c_maxQueryRetries = 10;

    // While polling a waitable error, re-ask the drive whether a cartridge is present at most this often
    private const int c_mediaPresenceCheckIntervalMs = 2000;

    private static readonly WIN32_ERROR[] c_retryableErrors = [
        WIN32_ERROR.ERROR_BUS_RESET,
        WIN32_ERROR.ERROR_MEDIA_CHANGED,
        WIN32_ERROR.ERROR_NOT_READY,
    ];

    private static readonly WIN32_ERROR[] c_endOfFileErrors = [
        WIN32_ERROR.ERROR_FILEMARK_DETECTED,
        WIN32_ERROR.ERROR_SETMARK_DETECTED,
        WIN32_ERROR.ERROR_END_OF_MEDIA,
        WIN32_ERROR.ERROR_NO_DATA_DETECTED,
        WIN32_ERROR.ERROR_HANDLE_EOF,
    ];

    private static readonly WIN32_ERROR[] c_tapemarkErrors = [
        WIN32_ERROR.ERROR_FILEMARK_DETECTED,
        WIN32_ERROR.ERROR_SETMARK_DETECTED,
        WIN32_ERROR.ERROR_END_OF_MEDIA,
    ];

    private static readonly WIN32_ERROR[] c_endOfMediaErrors = [
        WIN32_ERROR.ERROR_END_OF_MEDIA,
        WIN32_ERROR.ERROR_NO_DATA_DETECTED,
    ];

    // Errors treated as "still in progress" during PollForCompletion.
    // QUIRK DLT-V4: GetTapeStatus may return ERROR_IO_DEVICE instead of
    //  ERROR_NOT_READY while a bImmediate operation is still executing.
    private static readonly WIN32_ERROR[] c_waitableErrors = [
        WIN32_ERROR.ERROR_NOT_READY,
        WIN32_ERROR.ERROR_IO_DEVICE,
    ];
    #endregion

    #region *** State Properties ***

    public override bool IsOpen => !m_driveHandle.IsInvalid && !m_driveHandle.IsClosed && m_driveParams != null;
    public override bool HasMedia => IsOpen && m_mediaParams is not null;
    public override string DeviceName => $"\\\\.\\TAPE{m_driveNumber}";
    public override uint DriveNumber => m_driveNumber;
    public override string Vendor => string.IsNullOrEmpty(m_ltoVendor) ? "[generic]" : m_ltoVendor;
    public override string Product => string.IsNullOrEmpty(m_ltoProduct) ? "[unknown]" : m_ltoProduct;
    public override string Revision => m_ltoRevision; // SCSI INQUIRY Product Revision Level; empty when unknown

    public bool IsLto => m_ltoGeneration >= 0; // FIXME: To experiment with SCSI support on pre-LTO drives, set to 0. Otherwise, to 1
    public bool IsLto5Plus => m_ltoGeneration >= 5;
    public int LtoGeneration => m_ltoGeneration;

    #endregion

    #region *** Drive & Media Properties ***

    public override uint BlockSize => m_mediaParams?.BlockSize ?? 0U;
    public override uint MinBlockSize => m_driveParams?.MinimumBlockSize ?? 0U;
    public override uint MaxBlockSize => m_driveParams?.MaximumBlockSize ?? 0U;
    public override uint DefaultBlockSize => m_driveParams?.DefaultBlockSize ?? 0U;
    public override long Capacity => m_mediaParams?.Capacity ?? 0L;
    public override long Remaining => m_mediaParams?.Remaining ?? 0L;
    public override long Position => GetPosition();
    public override bool SupportsInitiatorPartition => m_driveParams?.MaximumPartitionCount > 1 && CreatesInitiatorPartitions;
    public override bool HasInitiatorPartition => (m_mediaParams?.PartitionCount ?? 0) > 1;
    public override bool SupportsSetmarks => m_driveParams?.SupportsSetmarks ?? false;
    public override bool SupportsSeqFilemarks => m_driveParams?.SupportsSeqFilemarks ?? false;

    private bool CreatesInitiatorPartitions => m_driveParams?.CreatesInitiatorPartitions ?? false;
    private bool CreatesFixedPartitions => m_driveParams?.CreatesFixedPartitions ?? false;
    private bool CreatesSelectPartitions => m_driveParams?.CreatesSelectPartitions ?? false;

    #endregion

    #region *** Early Warning Properties ***

    public override bool ReportsEarlyWarning => m_reportEw;

    public override bool ReportEarlyWarning(bool report)
    {
        if (IsLto)
        {
            m_reportEw = report;
            return true;
        }
        return false;
    }

    public override EarlyWarningMechanism EarlyWarningMechanism =>
        IsLto ? EarlyWarningMechanism.HardwareEarlyWarning : EarlyWarningMechanism.None;

    #endregion

    #region *** Drive Operations ***

    public override bool Open(uint driveNumber)
    {
        Close();

        m_driveNumber = driveNumber;

        m_driveHandle = PInvoke.CreateFile(
            DeviceName,
            (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_NONE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DEVICE,
            null);

        SetErrorFromPInvoke();

        if (WentBad)
        {
            LogErrorAsDebug("Failed to open drive");
            return false;
        }

        // Fill drive parameters with retry logic
        if (!Op(RefreshDriveParams).WithRetry().Run())
        {
            LogErrorAsDebug("Failed to fill drive parameters");
            return false;
        }

        // Probe & fill LTO information and configure LTO dispatch flags accordingly!
        ProbeForLtoInformation();
    
        m_logger.LogTrace("{Prefix}: Opened", LogPrefix);
        return true;
    }

    public override void Close()
    {
        m_driveHandle.Close();
        m_driveParams = null;
        m_mediaParams = null;

        m_blockingPositionOps.Clear();
        m_blockingPrepareOps.Clear();
        m_blockingTapemarkOps.Clear();

        m_positionQueryNeedsRetry = false;
        m_setPositionNeedsBlocking = false;

        m_capacityQuirkDrive = false; // reset capacity quirk on drive close
        m_anchoredCapacity = -1L; // reset anchored capacity on drive close

        LtoClose();
    }

    public override bool SetDriveParameters(bool compression, bool ecc, bool dataPadding, bool reportSetmarks, uint eotWarningZoneSize)
    {
        if (!IsOpen)
        {
            SetError(WIN32_ERROR.ERROR_INVALID_HANDLE);
            return false;
        }

        TAPE_SET_DRIVE_PARAMETERS driveParamsToSet;
        driveParamsToSet.Compression = compression;
        driveParamsToSet.ECC = ecc;
        driveParamsToSet.DataPadding = dataPadding;
        driveParamsToSet.ReportSetmarks = reportSetmarks;
        driveParamsToSet.EOTWarningZoneSize = eotWarningZoneSize;

        unsafe
        {
            SetError(PInvoke.SetTapeParameters(m_driveHandle, TAPE_INFORMATION_TYPE.SET_TAPE_DRIVE_INFORMATION, &driveParamsToSet));
        }

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Set drive parameters", LogPrefix);
        else
            LogErrorAsDebug("Failed to set drive parameters");

        return WentOK;
    }

    #endregion

    #region *** Media Operations ***

    public override bool LoadMedia()
    {
        if (!IsOpen)
        {
            SetError(WIN32_ERROR.ERROR_INVALID_HANDLE);
            return false;
        }

        // Try polled (bImmediate) mode with retry
        if (!Op(() => InvokePrepareTape(PREPARE_TAPE_OPERATION.TAPE_LOAD)).WithRetry().WithPoll().Run())
        {
            // Timeout is final — don't fall back
            if (LastErrorWin32 == Helpers.WIN32_ERROR_WAIT_TIMEOUT)
            {
                LogErrorAsDebug("Failed to load media (timed out)");
                return false;
            }

            // No cartridge is final too — neither waiting nor blocking mode will conjure one
            //  (ConfirmNoMedia promotes a sense-confirmed NOT READY to ERROR_NO_MEDIA_IN_DRIVE)
            if (LastErrorWin32 == WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE)
            {
                LogErrorAsInfo("No media in drive");
                return false;
            }

            // Other error — fall back to blocking mode with retry
            LogErrorAsWarning("Failed to load media using polled mode, falling back to blocking");

            if (!Op(() => InvokePrepareTapeBlocking(PREPARE_TAPE_OPERATION.TAPE_LOAD)).WithRetry().Run())
            {
                LogErrorAsDebug("Failed to load media using blocking mode");
                return false;
            }
        }

        m_capacityQuirkDrive = false; // reset capacity quirk on media change
        m_anchoredCapacity = -1L; // reset anchored capacity on media change

        // With media in, the drive answers mode-page queries definitively — learn (and log) the PEW
        //  capability once per handle. Cached; no consumer yet (Design-Pew §6.2)
        if (RefreshMediaParams())
            ProbeProgrammableEarlyWarningSupport();

        m_logger.LogTrace("{Prefix}: Media loaded", LogPrefix);
        return true;
    }


    public override bool UnloadMedia()
    {
        if (!IsOpen)
        {
            SetError(WIN32_ERROR.ERROR_INVALID_HANDLE);
            return false;
        }


        SetError(PInvoke.PrepareTape(m_driveHandle, PREPARE_TAPE_OPERATION.TAPE_UNLOAD, false));

        if (WentOK)
        {
            m_mediaParams = null;

            m_capacityQuirkDrive = false; // reset capacity quirk on media change
            m_anchoredCapacity = -1L; // reset anchored capacity on media change
            
            m_logger.LogTrace("{Prefix}: Media unloaded", LogPrefix);
        }
        else
            LogErrorAsDebug("Failed to unload media");

        return WentOK;
    }

    public override bool SetBlockSize(uint size)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        TAPE_SET_MEDIA_PARAMETERS mediaParamsToSet;
        mediaParamsToSet.BlockSize = size;

        unsafe
        {
            SetError(PInvoke.SetTapeParameters(m_driveHandle, TAPE_INFORMATION_TYPE.SET_TAPE_MEDIA_INFORMATION, &mediaParamsToSet));
        }

        if (WentOK)
        {
            RefreshMediaParams();
            m_logger.LogTrace("{Prefix}: Block size set to {Size}", LogPrefix, BlockSize);
        }
        else
            LogErrorAsDebug("Failed to set block size");

        return WentOK;
    }

    public override bool FormatMedia(long initiatorPartitionSize = -1)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        m_logger.LogTrace("{Prefix}: Formatting media", LogPrefix);

        if (m_useLtoPartitions)
        {
            // LTO FORMAT MEDIUM requires the tape to be at Initiator (if present) & BOT
            if (HasInitiatorPartition && !SetPositionToPartition(MediaPartition.Initiator, 0L))
            {
                LogErrorAsWarning("FORMAT LTO MEDIUM: failed to position to initiator partition");
                // Do NOT give up yet -- LTO format MAY still succeed
                // return false;
            }
            if (!Rewind())
            {
                LogErrorAsDebug("FORMAT LTO MEDIUM: failed to rewind before formatting");
                // If rewind failed, then format won't work with LTO-5+
                return false;
            }

            if (!PollForCompletion()) // ensure rewind completed
            {
                LogErrorAsWarning("FORMAT LTO MEDIUM: polling failed after rewind");
                // Do NOT give up yet -- LTO format MAY still succeed
                // return false;
            }

            uint formatError = (uint)WIN32_ERROR.NO_ERROR;

            if (initiatorPartitionSize > 0L && SupportsInitiatorPartition)
            {
                // LTO-5+ creates much larger initoiator partition than we request -- it will silently increase the actual size
                formatError = PInvoke.CreateTapePartition(m_driveHandle,
                    CREATE_TAPE_PARTITION_METHOD.TAPE_INITIATOR_PARTITIONS,
                    2 /*one initiator partition + one content partition*/, (uint)initiatorPartitionSize / (1024 * 1024) /*MB*/);
            }
            else
            {
                // LTO-5+ supports only TAPE_SELECT_PARTITIONS
                //  Do NOT attempt TAPE_FIXED_PARTITIONS: not only will it fail, but retrying with TAPE_SELECT_PARTITIONS might fail, too!
                formatError = PInvoke.CreateTapePartition(m_driveHandle, CREATE_TAPE_PARTITION_METHOD.TAPE_SELECT_PARTITIONS,
                    1 /*one common partition*/, 0 /*ignored*/);
            }
            m_logger.LogTrace("FORMAT LTO MEDIUM: CreateTapePartition returned 0x{Error:X8} for LTO format", formatError);

            // We now need to wait for completion
            if (!PollForCompletion())
            {
                LogErrorAsWarning("FORMAT LTO MEDIUM: polling failed after format");
                SetError(formatError); // preserve original format error for caller
            }

            if (WentOK)
                if (!Rewind())
                    LogErrorAsWarning("FORMAT LTO MEDIUM: rewind failed after format");
        }
        else // non-LTO-5+
        {
            if (initiatorPartitionSize > 0L && SupportsInitiatorPartition)
            {
                SetError(PInvoke.CreateTapePartition(m_driveHandle,
                    CREATE_TAPE_PARTITION_METHOD.TAPE_INITIATOR_PARTITIONS,
                    2 /*one initiator partition + one content partition*/, (uint)initiatorPartitionSize / (1024 * 1024) /*MB*/));
            }
            else
            {
                // Create single partition based on drive capabilities, with fallback chain.
                bool partitioned = false;

                if (CreatesFixedPartitions)
                {
                    SetError(PInvoke.CreateTapePartition(m_driveHandle, CREATE_TAPE_PARTITION_METHOD.TAPE_FIXED_PARTITIONS,
                        0 /*ignored*/, 0 /*ignored*/));
                    partitioned = WentOK;
                    if (WentBad)
                        m_logger.LogInformation("{Prefix}: TAPE_FIXED_PARTITIONS rejected for single partition — falling back to TAPE_SELECT_PARTITIONS", LogPrefix);
                }

                if (!partitioned && CreatesSelectPartitions)
                {
                    SetError(PInvoke.CreateTapePartition(m_driveHandle, CREATE_TAPE_PARTITION_METHOD.TAPE_SELECT_PARTITIONS,
                        1 /*one common partition*/, 0 /*ignored*/));
                    partitioned = WentOK;
                    if (WentBad)
                        m_logger.LogInformation("{Prefix}: TAPE_SELECT_PARTITIONS rejected for single partition — falling back to TAPE_INITIATOR_PARTITIONS", LogPrefix);
                }

                if (!partitioned && CreatesInitiatorPartitions)
                {
                    SetError(PInvoke.CreateTapePartition(m_driveHandle, CREATE_TAPE_PARTITION_METHOD.TAPE_INITIATOR_PARTITIONS,
                        1 /*one common partition*/, 0 /*ignored for single partition*/));
                    partitioned = WentOK;
                }

                if (!partitioned && !CreatesFixedPartitions && !CreatesSelectPartitions && !CreatesInitiatorPartitions)
                    SetError(WIN32_ERROR.NO_ERROR); // the drive doesn't support / need partitioning / formatting
            }
        }

        if (WentOK)
        {
            Op(() => InvokePrepareTape(PREPARE_TAPE_OPERATION.TAPE_LOAD)).WithRetry().WithPoll().Run();
            RefreshMediaParams();
            m_logger.LogTrace("{Prefix}: Formatted media", LogPrefix);
        }
        else
            LogErrorAsDebug("Failed to format media");

        return WentOK;
    }

    #endregion

    #region *** Read/Write Operations ***

    public override int Read(byte[] buffer, int offset, int count, out bool tapemark, out bool eof)
    {
        tapemark = false;
        eof = false;

#if TEST_HOOKS
        if (SimulateIOFailures.ShouldFailNow())
        {
            SetError(WIN32_ERROR.ERROR_IO_DEVICE);
            m_logger.LogWarning("{Prefix}: SIMULATED I/O read failure (counter {Counter})",
                LogPrefix, SimulateIOFailures.Counter);
            return 0;
        }
#endif

        uint read;
        bool bOK;

        unsafe
        {
            bOK = PInvoke.ReadFile(m_driveHandle, buffer.AsSpan(offset, count), out read,
                ref Unsafe.NullRef<System.Threading.NativeOverlapped>());
        }

        if (bOK)
            ResetError();
        else
            SetErrorFromPInvoke();

        if (WentBad)
        {
            if (c_tapemarkErrors.Contains(LastErrorWin32))
            {
                tapemark = true;
                LogErrorAsTrace("ReadDirect encountered tapemark");
            }

            if (c_endOfFileErrors.Contains(LastErrorWin32))
            {
                eof = true;
                LogErrorAsTrace("ReadDirect encountered EOF");
                ResetError(); // EOF is not an error for reads
            }

            if (!tapemark && !eof)
                LogErrorAsDebug("ReadDirect encountered error");
        }

        return (int)read;
    }

    public override int Write(byte[] buffer, int offset, int count,
        out bool tapemark, out bool pew, out bool ew, out bool eom)
    {
        if (IsLto)
        {
            var result = WriteDirect(buffer, offset, count,
                out tapemark, out pew, out ew, out eom);

            // only report PEW and EW if desired by the caller
            pew &= m_reportEw;
            ew &= m_reportEw;

            return result;
        }

        tapemark = false;
        pew = false;
        ew = false;
        eom = false;

#if TEST_HOOKS
        if (SimulateIOFailures.ShouldFailNow())
        {
            SetError(WIN32_ERROR.ERROR_IO_DEVICE);
            m_logger.LogWarning("{Prefix}: SIMULATED I/O write failure (counter {Counter})",
                LogPrefix, SimulateIOFailures.Counter);
            return 0;
        }
#endif

        uint written;
        bool bOK;

        unsafe
        {
            bOK = PInvoke.WriteFile(m_driveHandle, buffer.AsSpan(offset, count), out written,
                ref Unsafe.NullRef<System.Threading.NativeOverlapped>());
        }

        if (bOK)
            ResetError();
        else
            SetErrorFromPInvoke();

        if (WentBad)
        {
            if (c_tapemarkErrors.Contains(LastErrorWin32))
            {
                tapemark = true;
                LogErrorAsTrace("WriteDirect encountered tapemark");
            }

            if (c_endOfMediaErrors.Contains(LastErrorWin32))
            {
                eom = true;
                LogErrorAsInfo("WriteDirect encountered EOM");
                // Do NOT reset error for writes - EOM is significant
            }

            if (!tapemark && !eom && !ew)
                LogErrorAsDebug("WriteDirect encountered error");
        }

        return (int)written;
    }

    #endregion

    #region *** Positioning Operations ***

    public override bool SetPosition(long block)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_LOGICAL_BLOCK, 0, block)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Moved to block {Block}", LogPrefix, block);
        else
            LogErrorAsDebug("Failed to set position");

        return WentOK;
    }

    public override bool SetPositionToPartition(MediaPartition partition, long block)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        // LTO-5+: partition switching must go through SCSI LOCATE(10) // VALIDATE: not necessary
        //if (m_useLtoPartitions)
        //    return SetPositionToPartitionLto(partition, block);

        uint win32Partition = MapPartitionToWin32(partition);

        // QUIRK Sony AIT: must go to partition 1 before partition 2+
        //  No need for real LTO
        if (LtoGeneration < 1 && win32Partition > 1)
        {
            Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_LOGICAL_BLOCK, 1, 0)).WithRetry().Run();
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_LOGICAL_BLOCK, win32Partition, block)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Moved to partition {Partition} block {Block}", LogPrefix, partition, block);
        else
            m_logger.LogDebug("{Prefix}: Failed to move to partition {Partition} block {Block}", LogPrefix, partition, block);

        return WentOK;
    }

    public override long GetPosition()
    {
        if (!HasMedia)
            return -1;

        return InvokeGetTapePosition(out _, out uint blockLow, out uint blockHigh)
            ? Helpers.MakeLong(blockLow, blockHigh)
            : -1;
    }

    public override MediaPartition GetCurrentPartition()
    {
        if (!HasMedia)
            return MediaPartition.Current;

        return InvokeGetTapePosition(out uint win32Partition, out _, out _)
            ? MapWin32ToPartition(win32Partition)
            : MediaPartition.Current;
    }

    public override bool Rewind()
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_REWIND, 0 /*partition ignored*/, 0)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Rewound", LogPrefix);
        else
            LogErrorAsDebug("Failed to rewind");

        return WentOK;
    }

    public override bool SeekToEnd(MediaPartition partition = MediaPartition.Current)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        uint win32Partition = MapPartitionToWin32(partition);
        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_SPACE_END_OF_DATA, win32Partition, 0)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Seeked to end of partition {Partition}", LogPrefix, partition);
        else
            LogErrorAsDebug("Failed to seek to end");

        return WentOK;
    }

    public override bool SpaceFilemarks(int count)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_SPACE_FILEMARKS, 0, count)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Spaced {Count} filemark(s)", LogPrefix, count);
        else
            LogErrorAsDebug("Failed to space filemarks");

        return WentOK;
    }

    public override bool SpaceSetmarks(int count)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        if (count == 0)
        {
            ResetError();
            return true;
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_SPACE_SETMARKS, 0, count)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Spaced {Count} setmark(s)", LogPrefix, count);
        else
            LogErrorAsDebug("Failed to space setmarks");

        return WentOK;
    }

    public override bool SpaceSequentialFilemarks(int count)
    {
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        Op(() => InvokeSetPosition(TAPE_POSITION_METHOD.TAPE_SPACE_SEQUENTIAL_FMKS, 0, count)).WithRetry().Run();

        if (WentOK)
            m_logger.LogTrace("{Prefix}: Spaced {Count} sequential filemark(s)", LogPrefix, count);
        else
            LogErrorAsDebug("Failed to space sequential filemarks");

        return WentOK;
    }

    #endregion

    #region *** Tapemark Operations ***

    public override bool WriteFilemarks(uint count, out bool pew, out bool ew)
        => WriteTapemarks(TAPEMARK_TYPE.TAPE_FILEMARKS, count, out pew, out ew);

    public override bool WriteSetmarks(uint count, out bool pew, out bool ew)
        => WriteTapemarks(TAPEMARK_TYPE.TAPE_SETMARKS, count, out pew, out ew);

    /// <summary>Common body of <see cref="WriteFilemarks"/> / <see cref="WriteSetmarks"/>.</summary>
    private bool WriteTapemarks(TAPEMARK_TYPE type, uint count, out bool pew, out bool ew)
    {
        pew = false;
        ew = false;
        if (!HasMedia)
        {
            SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
            return false;
        }

        // Notice pewLocal/ewLocal are ordinary locals the Op(...) closure captures and passes
        //  as `out` to InvokeWriteTapemark. Read them back after the pipeline runs.
        bool pewLocal = false, ewLocal = false;
        Op(() => InvokeWriteTapemark(type, count, out pewLocal, out ewLocal))
            .WithRetry().WithPoll().Run();

        // Gate exactly like Write(): surface EW / PEW only when the caller asked
        pew = pewLocal && m_reportEw;
        ew = ewLocal && m_reportEw;

        string mark = type == TAPEMARK_TYPE.TAPE_SETMARKS ? "setmark" : "filemark";
        if (WentOK)
            m_logger.LogTrace("{Prefix}: Wrote {Count} {Mark}(s){Pew}{Ew}",
                LogPrefix, count, mark, pew ? " — programmable early warning" : "", ew ? " — early warning" : "");
        else
            LogErrorAsDebug($"Failed to write {mark}s");
        return WentOK;
    }

    #endregion

    #region *** Parameter Queries ***

    public override void FillDriveCapabilities(out DriveCapabilities parameters)
    {
        RefreshDriveParams();

        parameters = m_driveParams != null
            ? new DriveCapabilities(
                m_driveParams.Value.MinimumBlockSize,
                m_driveParams.Value.MaximumBlockSize,
                m_driveParams.Value.DefaultBlockSize,
                m_driveParams.Value.HasFeature(TAPE_GET_DRIVE_PARAMETERS_FEATURES_LOW.TAPE_DRIVE_COMPRESSION),
                m_driveParams.Value.HasFeature(TAPE_GET_DRIVE_PARAMETERS_FEATURES_LOW.TAPE_DRIVE_ECC),
                m_driveParams.Value.HasFeature(TAPE_GET_DRIVE_PARAMETERS_FEATURES_LOW.TAPE_DRIVE_PADDING),
                m_driveParams.Value.SupportsSetmarks,
                m_driveParams.Value.SupportsSeqFilemarks,
                m_driveParams.Value.MaximumPartitionCount > 1 && m_driveParams.Value.CreatesInitiatorPartitions)
            : default;
    }

    public override void FillMediaParameters(out MediaParameters parameters)
    {
        RefreshMediaParams();

        parameters = m_mediaParams is not null
            ? new MediaParameters(
                m_mediaParams.Value.Capacity,
                m_mediaParams.Value.Remaining,
                m_mediaParams.Value.BlockSize,
                m_mediaParams.Value.PartitionCount > 1,
                m_mediaParams.Value.WriteProtected)
            : default;
    }

    #endregion

    #region *** Private Helpers ***

    // === Fluent Operation Builder ===

    /// <summary>
    /// Lightweight fluent builder for composing retry and poll behaviors on tape operations.
    /// Usage: <c>Op(action).WithRetry().WithPoll().Run()</c>
    /// </summary>
    private readonly struct TapeOp(TapeDriveWin32Backend backend, Func<bool> action)
    {
        private readonly TapeDriveWin32Backend m_backend = backend;
        private readonly Func<bool> m_action = action;

        /// <summary>Wraps the action with retry logic for transient bus/media errors.</summary>
        public TapeOp WithRetry() { var a = m_action; var b = m_backend; return new(b, () => b.ApplyRetry(a)); }

        /// <summary>Appends GetTapeStatus polling after a successful bImmediate call.</summary>
        public TapeOp WithPoll() { var a = m_action; var b = m_backend; return new(m_backend, () =>
        {
            if (!a()) return false;
            return b.PollForCompletion();
        }); }

        /// <summary>Executes the composed operation chain.</summary>
        public bool Run() => m_action();
    }

    private TapeOp Op(Func<bool> action) => new(this, action);

    // === Retry & Poll Helpers ===

    private bool ApplyRetry(Func<bool> func)
    {
        int retryCount = 0;
        bool result;

        do
        {
            result = func();

            // NOT READY is retryable only while a cartridge may still become ready — an empty drive won't
            if (!result && c_retryableErrors.Contains(LastErrorWin32) && !ConfirmNoMedia())
            {
                retryCount++;
                m_logger.LogWarning("Retrying upon error: 0x{Error:X8} >{ErrorMessage}<; retry count: {Count}",
                    LastError, LastErrorMessage, retryCount);
                Thread.Sleep(c_retryDelayMs);
            }
            else
                break;

        } while (retryCount < c_maxRetries);

        return result;
    }

    /// <summary>
    /// Polls GetTapeStatus with exponential backoff until the drive reports completion or timeout.
    /// Returns true if the underlying operation succeeded, false on error or timeout.
    /// </summary>
    private bool PollForCompletion()
    {
#if TEST_HOOKS
        if (SimulateTimeoutFailures.ShouldFailNow())
        {
            SetError(Helpers.WIN32_ERROR_WAIT_TIMEOUT);
            m_logger.LogWarning("{Prefix}: SIMULATED timeout failure (counter {Counter})",
                LogPrefix, SimulateTimeoutFailures.Counter);
            return false;
        }
#endif

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int delayMs = -1; // -1 = first iteration, no delay
        long nextMediaCheckMs = 0L; // first waitable status is checked at once

        while (true)
        {
            SetError(PInvoke.GetTapeStatus(m_driveHandle));

            if (!c_waitableErrors.Contains(LastErrorWin32))
                return WentOK; // Completed (NO_ERROR) or failed with a real error

            // An empty drive reports the very same NOT READY as one becoming ready — ask the drive
            //  (throttled) so we don't wait out the whole OperationTimeout for a cartridge that isn't there
            if (sw.ElapsedMilliseconds >= nextMediaCheckMs)
            {
                if (ConfirmNoMedia())
                    return false;
                nextMediaCheckMs = sw.ElapsedMilliseconds + c_mediaPresenceCheckIntervalMs;
            }

            if (OperationTimeout != Timeout.InfiniteTimeSpan && sw.Elapsed >= OperationTimeout)
            {
                SetError(Helpers.WIN32_ERROR_WAIT_TIMEOUT);
                LogErrorAsWarning("Operation timed out");
                return false;
            }

            delayMs = NextPollDelay(delayMs);
            Thread.Sleep(delayMs);
        }
    }

    /// <summary>Exponential backoff: yield → 1ms → 4 → 16 → … → 1000ms cap.</summary>
    private static int NextPollDelay(int current) =>
        current < 0 ? 0               // first: yield (Sleep(0))
        : current == 0 ? 1            // then: 1ms
        : Math.Min(current * 4, c_maxPollDelayMs); // quadruple until cap

    /// <summary>
    /// Short-circuits the retry/poll loops for an empty drive: when the current error is a
    /// "still in progress" one (<see cref="c_waitableErrors"/>) AND the drive's sense data confirms
    /// no cartridge (<see cref="IsMediumNotPresent"/>), replaces it with the final
    /// <c>ERROR_NO_MEDIA_IN_DRIVE</c> and answers <see langword="true"/>.
    /// <para>Unlike a bus reset or a drive becoming ready, "no media" does not resolve by waiting.</para>
    /// </summary>
    private bool ConfirmNoMedia()
    {
        if (!c_waitableErrors.Contains(LastErrorWin32) || !IsMediumNotPresent())
            return false;

        SetError(WIN32_ERROR.ERROR_NO_MEDIA_IN_DRIVE);
        m_logger.LogDebug("{Prefix}: Drive reports no medium present \u2014 not waiting any longer", LogPrefix);
        return true;
    }

    // === Immediate-or-Blocking Dispatch ===

    /// <summary>
    /// Invokes a tape operation, preferring bImmediate=true. If the driver
    /// rejects immediate mode with ERROR_INVALID_FUNCTION, falls back to
    /// blocking and remembers the opcode for direct-blocking on future calls.
    /// </summary>
    private bool InvokeImmediateOrBlocking<TOpcode>(
        TOpcode opcode, HashSet<TOpcode> blockingOpcodes,
        Func<bool, bool> invoke) where TOpcode : notnull
    {
        if (!blockingOpcodes.Contains(opcode))
        {
            if (invoke(true))
                return true;

            if (LastErrorWin32 != WIN32_ERROR.ERROR_INVALID_FUNCTION)
                return false; // Real error — propagate

            // QUIRK: Drive rejected bImmediate=true for this operation.
            blockingOpcodes.Add(opcode);
            m_logger.LogInformation("{Prefix}: {Opcode} requires blocking mode — remembered for future calls",
                LogPrefix, opcode);
        }

        return invoke(false);
    }

    // === Invoke Helpers ===

    /// <summary>
    /// Self-contained SetTapePosition dispatch: issues the command, polls for
    /// completion, and verifies via GetTapePosition.
    /// <para>
    /// Callers use <c>Op(() => InvokeSetPosition(...)).WithRetry().Run()</c> — no
    /// <c>.WithPoll()</c> needed because polling is handled internally. This is
    /// necessary because the verification probe must run <em>after</em> polling
    /// but <em>before</em> the caller sees success.
    /// </para>
    /// <para>
    /// Three layers of quirk handling, each discovered at runtime:
    /// </para>
    /// <list type="number">
    /// <item><description>
    /// <b>DLT-V4 per-opcode rejection:</b> Some drives reject bImmediate=true
    /// for specific opcodes (e.g. TAPE_SPACE_FILEMARKS) with ERROR_INVALID_FUNCTION
    /// from SetTapePosition itself. Handled by <see cref="InvokeImmediateOrBlocking{TOpcode}"/>,
    /// which remembers the opcode and uses blocking for that opcode only.
    /// </description></item>
    /// <item><description>
    /// <b>DAT-320 premature completion (this method's verification):</b> The driver
    /// accepts bImmediate=true and GetTapeStatus polling reports NO_ERROR, but the
    /// drive has not physically finished. The verification probe catches this in
    /// two ways: (a) GetTapePosition returns ERROR_INVALID_FUNCTION (observed for
    /// partition switches), or (b) GetTapePosition returns NO_ERROR but with stale
    /// position data that doesn't match the expected result (observed for rewind
    /// where position stays at the old block instead of becoming 0). Position-value
    /// verification is applied for operations with predictable targets: TAPE_REWIND
    /// (must be 0) and TAPE_LOGICAL_BLOCK (must equal the requested offset).
    /// On first verification failure of either kind, <see cref="m_setPositionNeedsBlocking"/>
    /// flips permanently and ALL future positioning uses bImmediate=false.
    /// </description></item>
    /// <item><description>
    /// <b>DAT-320 position query settle time:</b> Even after blocking operations,
    /// GetTapePosition may need a brief settle delay. Handled separately by
    /// <see cref="InvokeGetTapePosition"/> with its own first-strike flag.
    /// </description></item>
    /// </list>
    /// </summary>
    private bool InvokeSetPosition(TAPE_POSITION_METHOD method, uint partition, long offset)
    {
        // Fast path: drive is known to need blocking for all positioning.
        // Bypasses InvokeImmediateOrBlocking entirely — the per-opcode HashSet
        // is irrelevant once the driver is globally untrustworthy.
        if (m_setPositionNeedsBlocking)
        {
            SetError(PInvoke.SetTapePosition(m_driveHandle, method, partition,
                Helpers.LoDWORD(offset), Helpers.HiDWORD(offset), false));
            if (!WentOK) return false;
            return PollForCompletion();
        }

        // Try immediate mode with DLT-V4 per-opcode fallback
        bool issued = InvokeImmediateOrBlocking(method, m_blockingPositionOps, immediate =>
        {
            SetError(PInvoke.SetTapePosition(m_driveHandle, method, partition,
                Helpers.LoDWORD(offset), Helpers.HiDWORD(offset), immediate));
            return WentOK;
        });
        if (!issued) return false;

        // Poll for completion
        if (!PollForCompletion()) return false;

        // Permanent supervision: verify that the drive genuinely completed the
        // operation. Uses raw PInvoke — NOT InvokeGetTapePosition — because the
        // retry wrapper would mask the ERROR_INVALID_FUNCTION we need to detect.
        // On well-behaved drives this is a single cheap metadata query per call.
        var probeResult = (WIN32_ERROR)PInvoke.GetTapePosition(
            m_driveHandle, TAPE_POSITION_TYPE.TAPE_LOGICAL_POSITION,
            out uint probePart, out uint probeLow, out uint probeHigh);

        if (probeResult == WIN32_ERROR.ERROR_INVALID_FUNCTION)
        {
            // The drive isn't truly ready — detected via hard failure.
            // Observed on DAT-320 for partition switches.
            return SwitchToBlocking(method, partition, offset,
                "GetTapePosition returned ERROR_INVALID_FUNCTION");
        }

        if (probeResult != WIN32_ERROR.NO_ERROR)
        {
            // Unexpected error from GetTapePosition — propagate as-is.
            SetError(probeResult);
            return false;
        }

        // GetTapePosition returned NO_ERROR — but is the position correct?
        // QUIRK DAT-320: For TAPE_REWIND the firmware returns NO_ERROR with
        //  the OLD position (e.g. 9 instead of 0) because the physical rewind
        //  hasn't completed. For operations with known target positions, compare
        //  the probe result to catch this stale-data variant.
        long probePosition = Helpers.MakeLong(probeLow, probeHigh);
        long? expectedPosition = method switch
        {
            TAPE_POSITION_METHOD.TAPE_REWIND => 0,
            TAPE_POSITION_METHOD.TAPE_LOGICAL_BLOCK => offset,
            _ => null // Can't predict result for spacing operations
        };

        if (expectedPosition != null && probePosition != expectedPosition)
        {
            // Position mismatch — the drive reported success but hasn't
            // physically reached the target. Same root cause, different symptom.
            return SwitchToBlocking(method, partition, offset,
                $"position mismatch (expected {expectedPosition}, got {probePosition})");
        }

        // For TAPE_LOGICAL_BLOCK with an explicit partition (> 0), also verify
        // the drive actually switched partitions.
        if (method == TAPE_POSITION_METHOD.TAPE_LOGICAL_BLOCK && partition > 0 && probePart != partition)
        {
            return SwitchToBlocking(method, partition, offset,
                $"partition mismatch (expected {partition}, got {probePart})");
        }

        // Verification passed — immediate mode is functioning for this call.
        return true;
    }

    /// <summary>
    /// First-strike handler: permanently switches all positioning to blocking mode
    /// and re-issues the failed operation in blocking mode.
    /// </summary>
    private bool SwitchToBlocking(TAPE_POSITION_METHOD method, uint partition, long offset, string reason)
    {
        m_setPositionNeedsBlocking = true;
        m_logger.LogInformation(
            "{Prefix}: {Method} verification failed ({Reason}) — ALL positioning switched to blocking mode for this session",
            LogPrefix, method, reason);

        // Re-issue in blocking mode — this is the one-time cost of detection
        SetError(PInvoke.SetTapePosition(m_driveHandle, method, partition,
            Helpers.LoDWORD(offset), Helpers.HiDWORD(offset), false));
        if (!WentOK) return false;
        return PollForCompletion();
    }

    /// <summary>Invokes PrepareTape with automatic immediate-to-blocking fallback.</summary>
    private bool InvokePrepareTape(PREPARE_TAPE_OPERATION operation) =>
        InvokeImmediateOrBlocking(operation, m_blockingPrepareOps, immediate =>
        {
            SetError(PInvoke.PrepareTape(m_driveHandle, operation, immediate));
            return WentOK;
        });

    /// <summary>Invokes PrepareTape with bImmediate=false (blocking).
    /// Used by <see cref="LoadMedia"/> for explicit blocking fallback on timeout.</summary>
    private bool InvokePrepareTapeBlocking(PREPARE_TAPE_OPERATION operation)
    {
        SetError(PInvoke.PrepareTape(m_driveHandle, operation, false));
        return WentOK;
    }

    /// <summary>Invokes WriteTapemark with automatic immediate-to-blocking fallback, surfacing the
    ///  programmable and physical early warnings the SCSI path reports (filemarks OR setmarks) as two
    ///  distinct flags. (P)EW is NOT an error — the mark was written.</summary>
    private bool InvokeWriteTapemark(TAPEMARK_TYPE type, uint count, out bool pew, out bool ew)
    {
        // pewInner/ewInner are ORDINARY locals (not out params) so the immediate/blocking closure below
        //  may capture them and pass them as `out` to ScsiWriteTapemarksDirect. A lambda cannot capture an
        //  out parameter directly, hence the locals + copy-out after dispatch. On an immediate→blocking
        //  fallback the closure runs twice; the locals then reflect the last (accepted) invocation.
        bool pewInner = false, ewInner = false;

        bool result = InvokeImmediateOrBlocking(type, m_blockingTapemarkOps, immediate =>
        {
            if (IsLto)
            {
                // SCSI direct path (real LTO + forced "LTO-0" AIT/DAT/DLT): avoids the tape.sys
                //  WriteTapemark false-EOM inside the EW zone AND surfaces physical EW. WSMK picks
                //  setmarks vs filemarks.
                ScsiWriteTapemarksDirect(setmarks: type == TAPEMARK_TYPE.TAPE_SETMARKS,
                    (int)count, immediate, out pewInner, out ewInner);
            }
            else
            {
                // Non-SCSI fallback: the Win32 API can't distinguish EW from a real EOM here.
                SetError(PInvoke.WriteTapemark(m_driveHandle, type, count, immediate));
                pewInner = false;
                ewInner = false;
            }
            return WentOK;
        });

        pew = pewInner;
        ew = ewInner;
        return result;
    }

    /// <summary>
    /// Queries tape position with automatic retry for drives that return
    /// ERROR_INVALID_FUNCTION when queried too soon after a bImmediate operation.
    /// Uses the same exponential backoff as <see cref="PollForCompletion"/>.
    /// </summary>
    private bool InvokeGetTapePosition(out uint win32Partition, out uint blockLow, out uint blockHigh)
    {
        // Pre-yield for known-quirky drives to prevent the first failed attempt
        if (m_positionQueryNeedsRetry)
            Thread.Sleep(0);

        SetError(PInvoke.GetTapePosition(m_driveHandle, TAPE_POSITION_TYPE.TAPE_LOGICAL_POSITION,
            out win32Partition, out blockLow, out blockHigh));

        if (WentOK || LastErrorWin32 != WIN32_ERROR.ERROR_INVALID_FUNCTION)
            return WentOK;

        // First strike — remember for future pre-yields
        if (!m_positionQueryNeedsRetry)
        {
            m_positionQueryNeedsRetry = true;
            m_logger.LogInformation("{Prefix}: GetTapePosition needs post-operation settle time \u2014 remembered for future calls",
                LogPrefix);
        }

        // Retry with exponential backoff (reuses NextPollDelay: 1ms \u2192 4 \u2192 16 \u2192 ...)
        int delayMs = 0;
        for (int attempt = 0; attempt < c_maxQueryRetries; attempt++)
        {
            delayMs = NextPollDelay(delayMs);
            Thread.Sleep(delayMs);

            SetError(PInvoke.GetTapePosition(m_driveHandle, TAPE_POSITION_TYPE.TAPE_LOGICAL_POSITION,
                out win32Partition, out blockLow, out blockHigh));

            if (WentOK || LastErrorWin32 != WIN32_ERROR.ERROR_INVALID_FUNCTION)
            {
                m_logger.LogInformation("{Prefix}: GetTapePosition succeeded after {Attempt} retries and up to {Delay}ms delay",
                    LogPrefix, attempt + 1, delayMs);
                return WentOK;
            }
        }

        m_logger.LogWarning("{Prefix}: GetTapePosition failed after {MaxRetries} retries and up to {Delay}ms delay",
            LogPrefix, c_maxQueryRetries, delayMs);
        return false;
    }

    // === Parameter & Mapping Helpers ===

    private bool RefreshDriveParams()
    {
        if (m_driveHandle.IsInvalid || m_driveHandle.IsClosed)
            return false;

        TAPE_GET_DRIVE_PARAMETERS driveParams;
        uint retSize;

        unsafe
        {
            retSize = (uint)sizeof(TAPE_GET_DRIVE_PARAMETERS);
            SetError(PInvoke.GetTapeParameters(m_driveHandle, GET_TAPE_DRIVE_PARAMETERS_OPERATION.GET_TAPE_DRIVE_INFORMATION,
                ref retSize, new Span<byte>(&driveParams, (int)retSize)));
        }

        if (WentOK)
            m_driveParams = driveParams;
        else
            LogErrorAsDebug("Failed to get drive parameters");

        return WentOK;
    }

    /// <summary>
    /// Refreshes the cached media parameters (<see cref="m_mediaParams"/>) from the tape class driver,
    /// correcting the CAPACITY field on drives that misreport it (notably Sony AIT).
    /// <para>
    /// <b>Healthy drives (common case):</b> the tape.sys figures pass through untouched (two comparisons).
    /// The largest capacity seen is tracked in <see cref="m_anchoredCapacity"/> to arm the collapse guard
    /// should the drive later prove quirky.
    /// </para>
    /// <para>
    /// <b>Quirky drives (AIT):</b> only the <c>Capacity</c> field is unreliable — it collapses far below the
    /// physical maximum after positioning (a 40 GB cartridge reads 21.56 MB). We reconstruct it from the
    /// drive's own stable LOG SENSE 0x31 maximum (<see cref="GetLtoCapacity"/>), falling back to the
    /// anti-collapse <see cref="m_anchoredCapacity"/> anchor, or the larger of the two tape.sys fields.
    /// </para>
    /// <para>
    /// <b>Remaining is left to tape.sys.</b> Physically, remaining is the EOD→EOM distance — invariant under
    /// head repositioning, changing only when a write establishes a new EOD. tape.sys reports a
    /// position-relative figure that equals this EOD→EOM truth exactly on the append path (head at EOD while
    /// writing) — which is the only place capacity decisions are made — and is what the drive's existing
    /// calibration was built against. It drifts during pure reads/repositions, but that is non-critical and
    /// the precise EOD/EW-landmark estimation lives one layer up in <c>EstimateActualRemaining</c>. We never
    /// swap it: <c>Capacity &lt; Remaining</c> signals a bad CAPACITY, not a transposed pair.
    /// </para>
    /// <para>
    /// <b>Note:</b> LOG SENSE 0x31 also exposes an EOD-based <c>remaining</c> that stayed constant across
    /// read-only motion in testing (unlike tape.sys) — a candidate to adopt as the Remaining source too,
    /// but it needs recalibration and reports "full" until the drive locates EOD. Deferred pending
    /// validation beyond the single AIT-2 under test.
    /// </para>
    /// </summary>
    /// <returns>True if the underlying <c>GetTapeParameters</c> query succeeded.</returns>
    private bool RefreshMediaParams()
    {
        if (!IsOpen)
            return false;

        TAPE_GET_MEDIA_PARAMETERS mediaParams;
        uint retSize;
        unsafe
        {
            retSize = (uint)sizeof(TAPE_GET_MEDIA_PARAMETERS);
            SetError(PInvoke.GetTapeParameters(m_driveHandle, GET_TAPE_DRIVE_PARAMETERS_OPERATION.GET_TAPE_MEDIA_INFORMATION,
                ref retSize, new Span<byte>(&mediaParams, (int)retSize)));
        }

        if (!WentOK)
        {
            LogErrorAsDebug("Failed to get media parameters");
            return false;
        }

        long cap = mediaParams.Capacity;
        long rem = mediaParams.Remaining;

        // --- AIT QUIRK detection: two cheap, SCSI-free tells that the CAPACITY reading is bogus ---
        //  capBelowRem : Capacity < Remaining — physically impossible (free can't exceed total),
        //                so the Capacity field, not the pair, is wrong. NOT a transposition.
        //  collapsed   : Capacity fell far below the anchored physical maximum.
        //  Either one, once seen, marks the drive quirky for the rest of the mount.
        bool capBelowRem = cap < rem;
        bool collapsed = IsCapacityCollapsed(cap);
        if ((capBelowRem || collapsed) && !m_capacityQuirkDrive)
        {
            m_capacityQuirkDrive = true;
            m_logger.LogTrace("{Prefix}: Capacity quirk detected ({Why}) → correction engaged for this mount",
                LogPrefix, capBelowRem ? "capacity below remaining" : "collapse below anchor");
        }

        if (m_capacityQuirkDrive)
            (cap, rem) = CorrectQuirkyCapacity(cap, rem);
        else if (cap > m_anchoredCapacity)
            m_anchoredCapacity = cap; // healthy: keep the anchor current — ~free, and arms collapse detection

        mediaParams.Capacity = cap;
        mediaParams.Remaining = Math.Min(rem, cap); // remaining can never exceed capacity
        Debug.Assert(mediaParams.Capacity >= mediaParams.Remaining);
        m_mediaParams = mediaParams;

        m_logger.LogTrace("Refreshed media parameters: Capacity {Capacity}, Remaining {Remaining}",
            Helpers.BytesToString(mediaParams.Capacity), Helpers.BytesToString(mediaParams.Remaining));
        return WentOK;
    }

    // Shared predicate so detection and the correction's restore branch agree exactly.
    private bool IsCapacityCollapsed(long cap)
        => m_anchoredCapacity > 0L && cap < m_anchoredCapacity * c_capacityCollapseFactor;

    /// <summary>
    /// Reconstructs a trustworthy CAPACITY on a drive known to misreport it; Remaining is returned
    /// UNCHANGED (tape.sys owns it — see <see cref="RefreshMediaParams"/> remarks). Capacity priority:
    /// the drive's own LOG SENSE 0x31 maximum (stable, position- and EOD-independent); else the
    /// anti-collapse anchor; else the larger of the two tape.sys fields (equals true capacity at BOT and
    /// seeds the anchor). We never swap — <c>Capacity &lt; Remaining</c> means a bad Capacity, not a
    /// transposed pair.
    /// </summary>
    private (long cap, long rem) CorrectQuirkyCapacity(long cap, long rem)
    {
        m_logger.LogTrace("{Prefix}: attempt to correct Capacity {Capacity}, Remaining {Remaining}; anchor at {Anchor}",
            LogPrefix, Helpers.BytesToStringLong(cap), Helpers.BytesToStringLong(rem), Helpers.BytesToStringLong(m_anchoredCapacity));

        // 1) Capacity from the authoritative source. LOG SENSE 0x31 exposes the MAXIMUM as its own
        //    parameter — stable regardless of head position OR EOD, so it needs no ordering fix. We take
        //    ONLY its capacity; its EOD-based 'remaining' is intentionally ignored here (Remaining stays
        //    on tape.sys for calibration compatibility).
        long ltoCap = -1L;
        if (m_ltoCapacitySupported != false && GetLtoCapacity(out long lrem, out long lcap))
        {
            m_logger.LogTrace("{Prefix}: LTO capacity reports: Capacity {Capacity}, Remaining {Remaining}",
                LogPrefix, Helpers.BytesToStringLong(lcap), Helpers.BytesToStringLong(lrem));
            ltoCap = lcap;
        }

        if (ltoCap >= 0L)
            cap = ltoCap;
        else
            // No firmware figure: the larger of the two tape.sys fields is the best capacity guess
            //  (at BOT it equals the true capacity), used to seed / refresh the anchor below.
            cap = Math.Max(cap, rem);

        // 2) Anchor defense: grow to the largest credible capacity, or restore from a collapse.
        if (cap > m_anchoredCapacity)
        {
            m_logger.LogTrace("{Prefix}: Capacity anchor {Old} → {New}",
                LogPrefix, Helpers.BytesToStringLong(m_anchoredCapacity), Helpers.BytesToStringLong(cap));
            m_anchoredCapacity = cap;
        }
        else if (IsCapacityCollapsed(cap))
        {
            m_logger.LogTrace("{Prefix}: Capacity collapse ignored: reported {Cap} << anchor {Anchor} → using anchor",
                LogPrefix, Helpers.BytesToStringLong(cap), Helpers.BytesToStringLong(m_anchoredCapacity));
            cap = m_anchoredCapacity;
        }

        // 3) Remaining: returned as tape.sys reported it. Position-relative, but equal to the true
        //    EOD→EOM distance on the append path (head at EOD) — the only place it drives decisions.
        return (cap, rem);
    }

    #endregion // *** Private Helpers ***

    #region *** Partition Mapping Helpers ***

    private uint MapPartitionToWin32(MediaPartition partition)
    {
        if (partition == MediaPartition.Current)
            return 0U; // In Win32 0 means "use current partition"

        if (HasInitiatorPartition)
        {
            // In Win32 partition 2 = initiator, partition 1 = content
            //  Notice: for LTO-5+ it's the same -> no need to check m_useLtoPartitions
            return partition == MediaPartition.Initiator ? 2U : 1U;
        }

        if (partition == MediaPartition.Initiator)
        {
            LogErrorAsWarning("Request to map initiator partition while none exists -> using content partition instead",
                nameof(MapPartitionToWin32));
        }

        // In Win32 partition 1 = common
        return 1U;
    }

    private MediaPartition MapWin32ToPartition(uint win32Partition)
    {
        if (win32Partition == 0U)
            return MediaPartition.Current;
        if (HasInitiatorPartition)
        {
            // In Win32 partition 2 = initiator, partition 1 = content
            //  Notice: for LTO-5+ it's the same -> no need to check m_useLtoPartitions
            return win32Partition == 2U ? MediaPartition.Initiator : MediaPartition.Content;
        }
        // In Win32 partition 1 = common
        return MediaPartition.Content;
    }

    #endregion // *** Partition Mapping Helpers ***
}