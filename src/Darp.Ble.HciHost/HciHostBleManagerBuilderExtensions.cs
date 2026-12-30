using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Usb;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

/// <summary> Registers the HCI backend </summary>
[SuppressMessage(
    "ApiDesign",
    "RS0026:Do not add multiple public overloads with optional parameters",
    Justification = "The port name tells the overloads apart; configuring is optional in both"
)]
public static class HciHostBleManagerBuilderExtensions
{
    // A timer takes 49.7 days, and the longest wait is one and a half times the command timeout
    private static readonly TimeSpan MaxCommandTimeout = TimeSpan.FromDays(30);

    /// <summary> Adds an adapter for every USB serial port whose device is listed in <see cref="SerialHciHostOptions.DeviceNameMapping"/> </summary>
    /// <param name="builder"> The builder </param>
    /// <param name="configure"> Configures the options </param>
    /// <returns> The builder </returns>
    public static BleManagerBuilder AddSerialHciHost(
        this BleManagerBuilder builder,
        Action<SerialHciHostOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new SerialHciHostOptions();
        configure?.Invoke(options);
        HciSettings settings = SettingsWith(options.CommandTimeout);
        var mapping = new Dictionary<(ushort VendorId, ushort ProductId), string>(options.DeviceNameMapping);
        return builder.AddBackend(
            new HciHostBackend(() =>
                [
                    .. UsbPort
                        .GetPortInfos()
                        .Where(port => mapping.ContainsKey((port.VendorId, port.ProductId)))
                        .Select(port =>
                            StreamSource(
                                $"{mapping[(port.VendorId, port.ProductId)]} ({port.Port})",
                                _ => ValueTask.FromResult(SerialHciPort.Open(port.Port)),
                                options.RandomAddress,
                                settings,
                                options.IncludeGattService
                            )
                        ),
                ]
            )
        );
    }

    /// <summary> Adds the adapter on the given serial port </summary>
    /// <param name="builder"> The builder </param>
    /// <param name="portName"> The serial port, e.g. COM3 or /dev/ttyACM0 </param>
    /// <param name="configure"> Configures the options </param>
    /// <returns> The builder </returns>
    public static BleManagerBuilder AddSerialHciHost(
        this BleManagerBuilder builder,
        string portName,
        Action<HciHostOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(portName);
        var options = new HciHostOptions();
        configure?.Invoke(options);
        HciHostAdapterSource source = StreamSource(
            options.Name ?? portName,
            _ => ValueTask.FromResult(SerialHciPort.Open(portName)),
            options.RandomAddress,
            SettingsWith(options.CommandTimeout),
            options.IncludeGattService
        );
        return builder.AddBackend(new HciHostBackend(() => [source]));
    }

    /// <summary>
    /// Adds the adapter of an HCI controller that speaks H4, the UART format of HCI, over a stream of your own, e.g. a
    /// network connection or a serial port with settings of its own
    /// </summary>
    /// <remarks>
    /// Each attempt to open the adapter that reaches <paramref name="openStream"/> calls it once, so an adapter that was
    /// closed, lost its controller or failed to open can be opened again. Every call has to return a new stream that starts
    /// with a packet and holds nothing an earlier session left unread. Openings at the same time call it at the same time.
    /// <para/>
    /// The adapter owns the stream once the call returned it. It uses only these members:
    /// <list type="bullet">
    /// <item><see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/>, one at a time. It returns the bytes that are
    /// there, without waiting for the buffer to fill up. 0 bytes mean that the controller is gone</item>
    /// <item><see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/>, one at a time, also while a read is
    /// pending. Each call has one whole packet, which has to be sent without a flush</item>
    /// <item><see cref="Stream.DisposeAsync"/>, once, also while a read and a write are pending. It has to end both and to
    /// release the connection; closing the adapter waits for them. The token of the read and the write is cancelled after
    /// that</item>
    /// </list>
    /// A read or write that fails means that the controller is lost: the connections end, the stream is disposed, and the
    /// adapter has to be opened again.
    /// </remarks>
    /// <param name="builder"> The builder </param>
    /// <param name="openStream">
    /// Connects to the controller and returns the open stream. What it opened before it throws, it has to close itself. A
    /// <see cref="BleOpenException"/> it throws reaches the caller of the opening as it is; any other exception becomes the
    /// cause of one with <see cref="BleOpenErrorKind.NotAvailable"/>. The token is cancelled when the caller gives up
    /// opening; any other exception then becomes the cause of an <see cref="OperationCanceledException"/>. When the caller
    /// gives up after the stream was returned, they get that exception too, but a command that was already sent is awaited
    /// first, until its answer or its timeout
    /// </param>
    /// <param name="configure"> Configures the options </param>
    /// <returns> The builder </returns>
    public static BleManagerBuilder AddHciHost(
        this BleManagerBuilder builder,
        Func<CancellationToken, ValueTask<Stream>> openStream,
        Action<HciHostOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(openStream);
        var options = new HciHostOptions();
        configure?.Invoke(options);
        HciHostAdapterSource source = StreamSource(
            options.Name,
            openStream,
            options.RandomAddress,
            SettingsWith(options.CommandTimeout),
            options.IncludeGattService
        );
        return builder.AddBackend(new HciHostBackend(() => [source]));
    }

    private static HciHostAdapterSource StreamSource(
        string? name,
        Func<CancellationToken, ValueTask<Stream>> openStream,
        BleAddress? randomAddress,
        HciSettings settings,
        bool includeGattService
    ) =>
        new(
            name,
            async (context, deviceSettings, cancellationToken) =>
            {
                // Before the stream opens, as nobody would close it if this throws
                ILogger<H4TransportLayer> logger = context.LoggerFactory.CreateLogger<H4TransportLayer>();
                return new H4TransportLayer(
                    await openStream(cancellationToken).ConfigureAwait(false),
                    deviceSettings,
                    logger
                );
            },
            randomAddress,
            settings,
            includeGattService
        );

    /// <summary>
    /// Refuses a command timeout without a limit, as such a command could not be given up, also not by cancelling the
    /// opening, and one that is too long for the timers
    /// </summary>
    private static HciSettings SettingsWith(TimeSpan commandTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(commandTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(commandTimeout, MaxCommandTimeout);
        return new HciSettings { CommandTimeout = commandTimeout };
    }
}
