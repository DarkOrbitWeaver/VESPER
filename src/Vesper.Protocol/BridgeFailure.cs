namespace Vesper.Engine;

/// <summary>
/// The reply a browser request receives when relaying it to the desktop fails.
/// Every accepted request is answered exactly once. An unanswered request holds its
/// browser caller until that caller's own deadline, which for transfers is minutes.
/// </summary>
public static class BridgeFailure
{
    public const string PrivilegeMismatch =
        "VESPER could not access the desktop connection. It may be running with different Windows privileges than your browser. Close VESPER and start it normally.";

    public static BridgeResponse FromException(string id, Exception error) => error switch
    {
        // PipeOptions.CurrentUserOnly refuses a pipe owned by another identity. That is how an
        // elevated desktop instance appears to the browser's unelevated helper. The desktop is
        // running, so starting a second instance would be wrong and waiting for it is futile.
        UnauthorizedAccessException => BridgeResponse.Fail(id, "app-unavailable", PrivilegeMismatch),
        IOException or InvalidDataException or OperationCanceledException or TimeoutException
            => BridgeResponse.Fail(id, "error", "The desktop connection failed while answering."),
        _ => BridgeResponse.Fail(id, "error", "The VESPER helper could not complete this request.")
    };
}
