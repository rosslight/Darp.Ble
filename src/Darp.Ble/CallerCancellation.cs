namespace Darp.Ble;

/// <summary> A call its caller cancels throws with the caller's token, whatever token the core waited with </summary>
/// <remarks>
/// Only for the places where the core waits, or lets a backend wait, with a token of its own: whoever adds a token translates
/// the cancellation back. A backend that got the caller's token owes the same, see <see cref="Backends.IBleBackend"/>
/// </remarks>
internal static class CallerCancellation
{
    /// <summary> Whether the caller cancelled, but the exception carries another token, which the caller does not know </summary>
    /// <param name="exception"> What the call ended with </param>
    /// <param name="cancellationToken"> The caller's token </param>
    public static bool LacksTokenOf(this OperationCanceledException exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested && exception.CancellationToken != cancellationToken;

    /// <summary> The same cancellation with the caller's token; an inner exception still says what the cancellation left behind </summary>
    /// <param name="exception"> What the call ended with </param>
    /// <param name="cancellationToken"> The caller's token </param>
    public static OperationCanceledException WithToken(
        this OperationCanceledException exception,
        CancellationToken cancellationToken
    ) => new(exception.Message, exception.InnerException, cancellationToken);
}
