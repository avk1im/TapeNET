using TapeLibNET.Drive;

namespace TapeLibNET.Tests.Drive;

/// <summary>
/// Pure unit tests for <see cref="TapeDriveWin32Backend.IsMediumNotPresentSense"/> — the sense classifier
///  behind the "no media in drive" fast failure. Only a DEFINITIVE "no cartridge" may cut the retry/poll loops
///  short; anything that may still become ready must keep waiting. No drive involved.
/// </summary>
public class MediumPresenceSenseTests
{
    private const byte KeyNoSense = 0x00;
    private const byte KeyNotReady = 0x02;
    private const byte KeyUnitAttention = 0x06;
    private const byte AscNotReady = 0x04;
    private const byte AscMediumNotPresent = 0x3A;
    private const byte AscMediumMayHaveChanged = 0x28;

    [Theory]
    [InlineData(0x00)] // MEDIUM NOT PRESENT
    [InlineData(0x01)] // - TRAY CLOSED
    [InlineData(0x02)] // - TRAY OPEN
    public void NotReady_MediumNotPresent_IsAbsent(byte ascq) =>
        Assert.True(TapeDriveWin32Backend.IsMediumNotPresentSense(KeyNotReady, AscMediumNotPresent, ascq));

    [Theory]
    [InlineData(0x03)] // - LOADABLE: an unthreaded cartridge LOAD may still pull in
    [InlineData(0x04)] // - MEDIUM AUXILIARY MEMORY ACCESSIBLE: cartridge present, not threaded
    public void NotReady_MediumNotPresent_Loadable_IsNotAbsent(byte ascq) =>
        Assert.False(TapeDriveWin32Backend.IsMediumNotPresentSense(KeyNotReady, AscMediumNotPresent, ascq));

    [Theory]
    [InlineData(KeyNotReady, AscNotReady, 0x01)]          // BECOMING READY
    [InlineData(KeyNotReady, AscNotReady, 0x02)]          // INITIALIZING COMMAND REQUIRED (needs LOAD)
    [InlineData(KeyNotReady, AscNotReady, 0x07)]          // OPERATION IN PROGRESS
    [InlineData(KeyUnitAttention, AscMediumMayHaveChanged, 0x00)] // cartridge just inserted
    [InlineData(KeyNoSense, AscMediumNotPresent, 0x00)]   // wrong sense key: not a NOT READY condition
    [InlineData(KeyNoSense, 0x00, 0x00)]                  // nothing to report
    public void TransientOrUnrelatedSense_IsNotAbsent(byte senseKey, byte asc, byte ascq) =>
        Assert.False(TapeDriveWin32Backend.IsMediumNotPresentSense(senseKey, asc, ascq));
}
