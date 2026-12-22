using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.HciHost;

internal static class HciCommands
{
    /// <summary> Runs a command; when the controller refuses it, fails with a <see cref="BleException"/> carrying the status </summary>
    public static async Task<TResult> RunAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResult
    >(this HciDevice device, TCommand command, string action, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResult : unmanaged, ICommandStatusResult, IBinaryReadable<TResult>
    {
        try
        {
            return await device
                .Host.QueryCommandCompletionAsync<TCommand, TResult>(command, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HciCommandFailedException e)
        {
            throw Failed(e.Status, action, e);
        }
    }

    public static BleException Failed(
        HciCommandStatus status,
        string action,
        HciCommandFailedException? innerException = null
    ) => new($"The controller could not {action}: {status}", false, (int)status, innerException);
}
