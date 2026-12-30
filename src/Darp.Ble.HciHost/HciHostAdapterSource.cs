using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Transport;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

/// <summary> One HCI controller; each opening opens a transport of its own and sets the controller up </summary>
internal sealed class HciHostAdapterSource(
    string? name,
    Func<BleBackendContext, HciSettings, CancellationToken, ValueTask<ITransportLayer>> openTransport,
    BleAddress? randomAddress,
    HciSettings settings,
    bool includeGattService
) : IBleAdapterSource
{
    private readonly Func<
        BleBackendContext,
        HciSettings,
        CancellationToken,
        ValueTask<ITransportLayer>
    > _openTransport = openTransport;
    private readonly BleAddress? _randomAddress = randomAddress;
    private readonly HciSettings _settings = settings;
    private readonly bool _includeGattService = includeGattService;

    public string? Name { get; } = name;

    public async Task<IBleAdapterDriver> OpenAsync(BleBackendContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BleAddress address = _randomAddress ?? BleAddress.NewRandomStaticAddress();
        HciSettings deviceSettings = _settings with { IncludeAddresses = context.IncludeAddresses };
        // What to close when the setup fails: the transport until a device owns it
        IAsyncDisposable? opened = null;
        try
        {
            ITransportLayer transport = await _openTransport(context, deviceSettings, cancellationToken)
                .ConfigureAwait(false);
            opened = transport;
            // Owned by the driver once the setup succeeded
            var device = new HciDevice(
                transport,
                address.Value,
                deviceSettings,
                context.TimeProvider,
                context.LoggerFactory
            );
            opened = device;
            return await HciHostAdapterDriver
                .OpenAsync(device, _includeGattService, context.LoggerFactory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (opened is not null)
                await CloseAsync(opened, deviceSettings, context.LoggerFactory).ConfigureAwait(false);
            // Whoever opens the stream knows best why it could not
            if (e is BleOpenException)
                throw;
            // Whatever ended the opening, e.g. the timeout of a command that was sent before: the caller gave up
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(e.Message, e, cancellationToken);
            throw new BleOpenException(
                BleOpenErrorKind.NotAvailable,
                $"The HCI controller '{Name}' could not be set up: {e.Message}",
                isTransient: IsTransient(e),
                nativeCode: (e as BleException)?.NativeCode,
                innerException: e
            );
        }
    }

    private async Task CloseAsync(IAsyncDisposable opened, HciSettings deviceSettings, ILoggerFactory loggerFactory)
    {
        try
        {
            await opened.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception closingFailure)
        {
            // The caller needs to know why the setup failed
            loggerFactory
                .CreateLogger<HciHostAdapterSource>()
                .LogControllerCleanupFailed(Name, deviceSettings.Exception(closingFailure));
        }
    }

    /// <summary>
    /// Whether the controller did not answer in time or failed, or its connection had an error, also as the cause of a failed
    /// command. Bytes that are no packet count too: they may be the rest of one from an earlier session
    /// </summary>
    private static bool IsTransient(Exception exception) =>
        exception
            is TimeoutException
                or IOException
                or UnauthorizedAccessException
                or HciHardwareErrorException
                or InvalidH4PacketTypeException
        || (exception.InnerException is { } cause && IsTransient(cause));
}
