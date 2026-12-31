using System.Threading.Channels;
using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> A connection from both of its ends, the same on every backend </summary>
public abstract class ConnectionScenarios(Backend backend)
{
    private readonly Backend _backend = backend;
    private readonly HeldReads _reads = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnection_LastsUntilEitherSideDisconnects_WhichEndsWhatIsRunningOnBoth(bool byTheHost)
    {
        await using ScenarioLink link = await ConnectAsync();
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];
        link.Connection.Address.ShouldBe(link.Advertising.RandomAddress);
        link.Central.Central.Connections.ShouldBe([link.Connection]);
        link.ConnectedCentral.Address.ShouldBe(link.Central.RandomAddress);
        Task<byte[]> read = characteristic.ReadAsync(Token);
        HeldRead handler = await _reads.NextAsync();

        await (
            byTheHost ? link.ConnectedCentral.DisconnectAsync(Token) : link.Connection.DisconnectAsync(Token)
        ).WithWatchdog();

        // Not an error the host answered with: its cancelled handler answers nothing
        await Should.ThrowAsync<BleDisconnectedException>(read.WithWatchdog());
        link.Connection.Disconnected.IsCompleted.ShouldBeTrue();
        await handler.Cancelled.WithWatchdog();
        DisconnectInfo atTheCentral = await link.Connection.Disconnected;
        DisconnectInfo atTheHost = await link.ConnectedCentral.Disconnected.WithWatchdog();
        atTheCentral.Reason.ShouldBe(byTheHost ? DisconnectReason.RemoteRequest : DisconnectReason.LocalRequest);
        atTheHost.Reason.ShouldBe(byTheHost ? DisconnectReason.LocalRequest : DisconnectReason.RemoteRequest);
        link.Central.Central.Connections.ShouldBeEmpty();
        link.Host.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        await Should.ThrowAsync<BleDisconnectedException>(characteristic.ReadAsync(Token).WithWatchdog());
    }

    [Fact]
    public async Task ARequestCancelledAfterItWasSent_KeepsTheLinkUntilItsLateAnswer_AndTheNextGetsItsOwn()
    {
        await using ScenarioLink link = await ConnectAsync();
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<byte[]> cancelled = characteristic.ReadAsync(cancel.Token);
        HeldRead late = await _reads.NextAsync();

        await cancel.CancelAsync();
        OperationCanceledException exception = await Should.ThrowAsync<OperationCanceledException>(
            cancelled.WithWatchdog()
        );
        Task<byte[]> next = characteristic.ReadAsync(Token);
        late.Answer([1]);
        (await _reads.NextAsync()).Answer([2]);

        exception.CancellationToken.ShouldBe(cancel.Token);
        (await next.WithWatchdog()).ShouldBe([2]);
    }

    [Fact]
    public async Task ARequestWithoutAnswer_EndsTheConnectionAfterTheAttTimeout()
    {
        await using ScenarioLink link = await ConnectAsync();
        Task<byte[]> read = (await link.DiscoverAsync())[0].ReadAsync(Token);
        await _reads.NextAsync();

        link.Time.Advance(TimeSpan.FromSeconds(29));
        read.IsCompleted.ShouldBeFalse();
        link.Time.Advance(TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<BleDisconnectedException>(read.WithWatchdog());
        (await link.Connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
    }

    private Task<ScenarioLink> ConnectAsync() =>
        ScenarioLink.ConnectAsync(_backend, service =>
            service.AddCharacteristic(0xFF01, GattProperty.Read, onRead: _reads.OnReadAsync)
        );

    /// <summary> The reads a host got, each answered by the test </summary>
    private sealed class HeldReads
    {
        private readonly Channel<HeldRead> _reads = Channel.CreateUnbounded<HeldRead>();

        public ValueTask<byte[]> OnReadAsync(ConnectedCentral central, CancellationToken cancellationToken)
        {
            var read = new HeldRead(cancellationToken);
            _reads.Writer.TryWrite(read);
            return new ValueTask<byte[]>(read.Value);
        }

        public Task<HeldRead> NextAsync() => _reads.Reader.ReadAsync(Token).AsTask().WithWatchdog();
    }

    private sealed class HeldRead
    {
        private readonly TaskCompletionSource<byte[]> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeldRead(CancellationToken cancellationToken)
        {
            Value = _answer.Task.WaitAsync(cancellationToken);
            cancellationToken.Register(_cancelled.SetResult);
        }

        /// <summary> What the handler returns </summary>
        public Task<byte[]> Value { get; }

        /// <summary> Completes when the host cancels the handler </summary>
        public Task Cancelled => _cancelled.Task;

        public void Answer(byte[] value) => _answer.SetResult(value);
    }
}

public sealed class MockConnectionScenarios() : ConnectionScenarios(Backend.Mock);

public sealed class HciHostConnectionScenarios() : ConnectionScenarios(Backend.HciHost);
