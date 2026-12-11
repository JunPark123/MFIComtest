namespace FujiIndexTest;

record UsbTransfer(bool Ok, int Length, uint LastError, uint NtStatus, uint UsbdStatus, double DurationMs)
{
    public string Description => $"ok={Ok};length={Length};lastError=0x{LastError:X8};ntStatus=0x{NtStatus:X8};usbdStatus=0x{UsbdStatus:X8};durationMs={DurationMs:F1}";
}

static class UsbTransport
{
    // Verified against supplied Fuji iMus03 Application forUSB Ver1.01:
    // UsbProtocol.TransfersThread uses OUT=8, IN=1024. Older Bulkloop sample differs.
    public const int CommandSize = 8;
    public const int ResponseSize = 1024;
    public static byte[] Command(bool clear = false)
    {
        byte[] command = new byte[CommandSize];
        command[0] = clear ? (byte)0 : (byte)1;
        return command;
    }
}
