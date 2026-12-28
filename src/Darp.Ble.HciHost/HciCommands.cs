using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.HciHost;

/// <summary>
/// The edge of the drivers, where the outcome of a command becomes an exception the app may see. Connecting has its own
/// kinds of failure in <see cref="Connections.HciHostCentralDriver"/>, and taking a link down in <see cref="Connections.HciDisconnects"/>
/// </summary>
internal static class HciCommands
{
    /// <summary> Runs a command the controller answers once it is done </summary>
    /// <param name="device"> The controller </param>
    /// <param name="command"> The command </param>
    /// <param name="action"> What the command does, as in "The controller could not start scanning" </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent </param>
    /// <returns> The answer of the controller, which accepted the command </returns>
    /// <exception cref="BleException"> The command failed </exception>
    public static async Task<TResult> RunAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResult
    >(this HciDevice device, TCommand command, string action, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResult : unmanaged, ICommandStatusResult, IBinaryReadable<TResult>
    {
        (CommandOutcome outcome, TResult answer) = await device
            .Host.RunCommandAsync<TCommand, TResult>(command, onAnswered: null, cancellationToken)
            .ConfigureAwait(false);
        outcome.ThrowIfFailed(action, cancellationToken);
        return answer;
    }

    /// <summary> Sets the random address, which the device keeps too </summary>
    /// <exception cref="BleException"> The command failed; the device keeps the address it had </exception>
    public static async Task ChangeRandomAddressAsync(
        this HciDevice device,
        ulong address,
        CancellationToken cancellationToken
    )
    {
        CommandOutcome outcome = await device.SetRandomAddressAsync(address, cancellationToken).ConfigureAwait(false);
        outcome.ThrowIfFailed("set the random address", cancellationToken);
    }

    /// <summary> Throws unless the controller accepted the command </summary>
    /// <exception cref="BleException"> The command failed </exception>
    /// <exception cref="OperationCanceledException"> The caller cancelled it before it was sent </exception>
    public static void ThrowIfFailed(this CommandOutcome outcome, string action, CancellationToken cancellationToken)
    {
        if (outcome.IsAccepted)
            return;
        throw outcome.Result is CommandResult.Cancelled
            ? outcome.ToException(cancellationToken)
            : outcome.ToBleException(action);
    }

    /// <summary> The failure of a command that was neither accepted nor cancelled. Once the session is over, trying again cannot help </summary>
    public static BleException ToBleException(this CommandOutcome outcome, string action)
    {
        Exception failure = outcome.ToException(CancellationToken.None);
        return outcome.Result is CommandResult.Refused
            ? Failed(outcome.Status, action, failure)
            : new BleException($"The controller could not {action}: {failure.Message}", failure);
    }

    /// <summary> The controller refused, now or in a later event </summary>
    public static BleException Failed(HciCommandStatus status, string action, Exception? innerException = null) =>
        new($"The controller could not {action}: {status}", isTransient: false, (int)status, innerException);
}
