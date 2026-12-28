using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Transport;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A transport with a buffer: it takes a disconnect without passing it on, and the host may read late what arrived </summary>
internal sealed class HeldBackTransport(ITransportLayer controller) : ITransportLayer
{
    private readonly ITransportLayer _controller = controller;
    private readonly TaskCompletionSource<IHciPacket> _heldBack = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary> The disconnect the host sent </summary>
    public Task<IHciPacket> HeldBack => _heldBack.Task;

    /// <summary> Runs when a packet arrived, before the host reads it </summary>
    public Action? BeforeReceive { get; set; }

    public void Enqueue(IHciPacket packet)
    {
        if (packet is not HciCommandPacket<HciDisconnectCommand>)
        {
            _controller.Enqueue(packet);
            return;
        }
        HciCommandPacket.TryReadLittleEndian(packet.ToArrayLittleEndian(), out var copy).ShouldBeTrue();
        _heldBack.SetResult(copy);
    }

    public ValueTask InitializeAsync(
        Action<HciPacket> onReceived,
        Action<Exception> onError,
        CancellationToken cancellationToken
    ) =>
        _controller.InitializeAsync(
            packet =>
            {
                BeforeReceive?.Invoke();
                onReceived(packet);
            },
            onError,
            cancellationToken
        );

    public ValueTask DisposeAsync() => _controller.DisposeAsync();
}
