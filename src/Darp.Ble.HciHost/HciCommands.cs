using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.HciHost;

/// <summary> Runs commands for the drivers. Every command after the controller's setup goes through here, so its failure is always a <see cref="BleException"/> </summary>
/// <remarks>
/// The exception has a <see cref="BleException.NativeCode"/> only when the controller refused, i.e. the command had no
/// effect. It is transient when the answer did not come in time; what the controller did is unknown then
/// </remarks>
internal static class HciCommands
{
    /// <inheritdoc cref="RunAsync{TCommand,TResult}(HciDevice,TCommand,string,Action?,CancellationToken)"/>
    public static Task<TResult> RunAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResult
    >(this HciDevice device, TCommand command, string action, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResult : unmanaged, ICommandStatusResult, IBinaryReadable<TResult> =>
        device.RunAsync<TCommand, TResult>(command, action, onAccepted: null, cancellationToken);

    /// <summary> Runs a command the controller answers once it is done </summary>
    /// <param name="device"> The controller </param>
    /// <param name="command"> The command </param>
    /// <param name="action"> What the command does, as in "The controller could not start scanning" </param>
    /// <param name="onAccepted"> Called on the read loop once the controller accepted the command, before the events after its answer are handled </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent </param>
    /// <returns> The answer of the controller, which accepted the command </returns>
    /// <exception cref="BleException"> The command failed </exception>
    public static async Task<TResult> RunAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResult
    >(this HciDevice device, TCommand command, string action, Action? onAccepted, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResult : unmanaged, ICommandStatusResult, IBinaryReadable<TResult>
    {
        Task<TResult> running = device.Host.QueryCommandCompletionAsync<TCommand, TResult>(
            command,
            timeout: null,
            onAccepted,
            cancellationToken
        );
        await TranslateAsync(running, action).ConfigureAwait(false);
        return await running.ConfigureAwait(false);
    }

    /// <summary> Runs a command the controller only accepts; an event tells its outcome later </summary>
    /// <param name="device"> The controller </param>
    /// <param name="command"> The command </param>
    /// <param name="action"> What the command does, as in "The controller could not start scanning" </param>
    /// <param name="onSent"> Called once the command is sent; from then on the controller may act on it, whatever the returned task says </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent </param>
    /// <exception cref="BleException"> The command failed </exception>
    public static Task StartAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand
    >(this HciDevice device, TCommand command, string action, Action? onSent, CancellationToken cancellationToken)
        where TCommand : unmanaged, IHciCommand =>
        TranslateAsync(device.Host.QueryCommandStatusAsync(command, onSent, cancellationToken), action);

    /// <summary> Sets the random address, which the device keeps too </summary>
    /// <exception cref="BleException"> The command failed; the device keeps the address it had </exception>
    public static Task ChangeRandomAddressAsync(
        this HciDevice device,
        ulong address,
        CancellationToken cancellationToken
    ) => TranslateAsync(device.SetRandomAddressAsync(address, cancellationToken), "set the random address");

    /// <summary> The controller refused, now or in a later event </summary>
    public static BleException Failed(HciCommandStatus status, string action, Exception? innerException = null) =>
        new($"The controller could not {action}: {status}", isTransient: false, (int)status, innerException);

    /// <summary> The one place where a failure of the HCI layer becomes one the app may see </summary>
    private static async Task TranslateAsync(Task command, string action)
    {
        try
        {
            await command.ConfigureAwait(false);
        }
        catch (HciCommandFailedException e)
        {
            throw Failed(e.Status, action, e);
        }
        catch (Exception e) when (e is HciException or TimeoutException)
        {
            throw new BleException(
                $"The controller could not {action}: {e.Message}",
                isTransient: e is TimeoutException,
                nativeCode: null,
                e
            );
        }
    }
}
