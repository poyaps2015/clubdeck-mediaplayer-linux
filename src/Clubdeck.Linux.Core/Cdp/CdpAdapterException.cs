namespace Clubdeck.Linux.Core.Cdp;

public enum CdpErrorCode
{
    EndpointUnreachable,
    NoValidPageTarget,
    UnsafeTargetEndpoint,
    TargetDisconnected,
    CommandTimeout,
    ProtocolError,
    EvaluationError,
    InvalidPayload
}

/// <summary>
/// Structured exception for CDP discovery, transport, and read-only evaluation failures.
/// Messages are sanitized so credentials or raw URL parameters are never exposed.
/// </summary>
public sealed class CdpAdapterException : Exception
{
    public CdpErrorCode ErrorCode { get; }

    public CdpAdapterException(CdpErrorCode errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}
