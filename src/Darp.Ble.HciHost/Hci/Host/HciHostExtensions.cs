using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.Hci.Host;

/// <summary>
/// Provides convenience methods for commonly used HCI host commands.
/// </summary>
internal static class HciHostExtensions
{
    /// <summary>
    /// Sends a parameterless HCI command and waits for its command-complete response.
    /// </summary>
    /// <param name="hciHost">The host used to send the command.</param>
    /// <param name="cancellationToken">Cancels the command while waiting for the response.</param>
    /// <typeparam name="TCommand">The HCI command type to send.</typeparam>
    /// <typeparam name="TResponse">The decoded command-complete response type.</typeparam>
    /// <returns>The decoded command-complete response of a command the controller accepted.</returns>
    /// <exception cref="HciCommandFailedException">The controller refused the command, whichever event told it.</exception>
    /// <exception cref="TimeoutException">The controller did not answer in time.</exception>
    /// <exception cref="HciException">The transport failed or refused the command, or the answer could not be read.</exception>
    public static Task<TResponse> QueryCommandCompletionAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(this HciHost hciHost, CancellationToken cancellationToken = default)
        where TCommand : unmanaged, IHciCommand
        where TResponse : unmanaged, ICommandStatusResult, IBinaryReadable<TResponse>
    {
        ArgumentNullException.ThrowIfNull(hciHost);
        return hciHost.QueryCommandCompletionAsync<TCommand, TResponse>(default, timeout: null, cancellationToken);
    }

    /// <summary>
    /// Sends an HCI command and waits for its command-complete response.
    /// </summary>
    /// <param name="hciHost">The host used to send the command.</param>
    /// <param name="command">The command to transmit.</param>
    /// <param name="cancellationToken">Cancels the command while waiting for the response.</param>
    /// <typeparam name="TCommand">The HCI command type to send.</typeparam>
    /// <typeparam name="TParameters">The decoded command-complete response type.</typeparam>
    /// <returns>The decoded command-complete response of a command the controller accepted.</returns>
    /// <exception cref="HciCommandFailedException">The controller refused the command, whichever event told it.</exception>
    /// <exception cref="TimeoutException">The controller did not answer in time.</exception>
    /// <exception cref="HciException">The transport failed or refused the command, or the answer could not be read.</exception>
    public static Task<TParameters> QueryCommandCompletionAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TParameters
    >(this HciHost hciHost, TCommand command, CancellationToken cancellationToken = default)
        where TCommand : IHciCommand
        where TParameters : unmanaged, ICommandStatusResult, IBinaryReadable<TParameters>
    {
        ArgumentNullException.ThrowIfNull(hciHost);
        return hciHost.QueryCommandCompletionAsync<TCommand, TParameters>(command, timeout: null, cancellationToken);
    }

    /// <summary>
    /// Sends an HCI command the controller answers with a command-status event, and waits until it accepted the command.
    /// </summary>
    /// <param name="hciHost">The host used to send the command.</param>
    /// <param name="command">The command to transmit.</param>
    /// <param name="onSent">Called once the transport took the command, before the returned task ends. From then on the controller may act on it, whatever the task says. Must not block.</param>
    /// <param name="cancellationToken">Cancels the command while waiting for the response.</param>
    /// <typeparam name="TCommand">The HCI command type to send.</typeparam>
    /// <returns>A task that completes once the controller accepted the command; its outcome follows in another event.</returns>
    /// <exception cref="HciCommandFailedException">The controller refused the command, whichever event told it.</exception>
    /// <exception cref="TimeoutException">The controller did not answer in time.</exception>
    /// <exception cref="HciException">The transport failed or refused the command, or the answer could not be read.</exception>
    public static Task QueryCommandStatusAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand
    >(
        this HciHost hciHost,
        TCommand command = default,
        Action? onSent = null,
        CancellationToken cancellationToken = default
    )
        where TCommand : unmanaged, IHciCommand
    {
        ArgumentNullException.ThrowIfNull(hciHost);
        return StartOrThrowAsync(hciHost, command, onSent, cancellationToken);
    }

    // Only for tests that speak to the host itself; goes with them
    private static async Task StartOrThrowAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand
    >(HciHost hciHost, TCommand command, Action? onSent, CancellationToken cancellationToken)
        where TCommand : unmanaged, IHciCommand
    {
        AclConnection? link = null;
        if (command is Payload.Command.HciDisconnectCommand disconnect)
            hciHost.Device.TryGetConnection(disconnect.ConnectionHandle, out link);
        CommandOutcome outcome = await hciHost
            .SendCommandAsync(command, link, read: null, onAnswered: outcome => link?.OnDisconnectAnswered(outcome, isStalled: false), cancellationToken)
            .ConfigureAwait(false);
        onSent?.Invoke();
        if (!outcome.IsAccepted)
            throw outcome.ToException(cancellationToken);
    }
}
