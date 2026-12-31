namespace AlicePC.Firmware;

public enum FlasherErrorCode
{
    Unknown = 0,
    PortNotFound,
    PortBusy,
    PortOpenFailed,
    SyncFailed,
    WrongChip,
    SecurityUnsupported,
    ProtocolError,
    CommandFailed,
    Timeout,
    FlashEraseFailed,
    FlashDataFailed,
    FlashWriteTimeout,
    Md5Mismatch,
    TransportLost,
    Cancelled,
    ImageInvalid,
    ImageIntegrityMismatch,
    SegmentValidationFailed,
    AlreadyInBootloader,
    StubDetected,
    Argument,
}

/// <summary>Typed error for the native flasher; <see cref="Code"/> is stable for UI mapping.</summary>
public sealed class FlasherException : Exception
{
    public FlasherErrorCode Code { get; }
    public int? RomStatus { get; }

    public FlasherException(FlasherErrorCode code, string message, Exception? inner = null, int? romStatus = null)
        : base(message, inner)
    {
        Code = code;
        RomStatus = romStatus;
    }
}
