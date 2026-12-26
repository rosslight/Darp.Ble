using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Backends;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload.Att;
using Darp.Utils.Messaging;

namespace Darp.Ble.HciHost.Gatt;

/// <summary>
/// The ATT client of one link. The core sends one request at a time and owns the ATT timeout,
/// so a request waits for its answer without a timeout of its own until the link ends
/// </summary>
internal sealed class AttClient(AclConnection connection)
{
    private readonly AclConnection _connection = connection;
    private readonly Lock _lock = new();
    private IPendingResponse? _pending;
    private Exception? _ended;

    /// <summary> Sends one request as one transaction and waits for its answer </summary>
    /// <exception cref="GattException"> The peer answered with an ATT error </exception>
    /// <exception cref="BleException"> The peer's answer is malformed, or the link ended </exception>
    public async Task<TResponse> QueryAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TRequest request, GattRequest gattRequest)
        where TRequest : IAttPdu, IBinaryWritable
        where TResponse : struct, IAttPdu, IBinaryReadable<TResponse>
    {
        AttResponse<TResponse> response = await SendAsync<TRequest, TResponse>(request, gattRequest)
            .ConfigureAwait(false);
        return response.IsError ? throw Failed(request.OpCode, response.Error) : response.Value;
    }

    /// <summary>
    /// Like <see cref="QueryAsync{TRequest,TResponse}"/>, but null when the peer answers with the given error, which is
    /// an expected end, e.g. no attribute left in a discovery's range
    /// </summary>
    public async Task<TResponse?> QueryUnlessAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TRequest request, AttErrorCode expected, GattRequest gattRequest)
        where TRequest : IAttPdu, IBinaryWritable
        where TResponse : struct, IAttPdu, IBinaryReadable<TResponse>
    {
        AttResponse<TResponse> response = await SendAsync<TRequest, TResponse>(request, gattRequest)
            .ConfigureAwait(false);
        if (!response.IsError)
            return response.Value;
        return response.Error.ErrorCode == expected ? null : throw Failed(request.OpCode, response.Error);
    }

    /// <summary>
    /// Finds the attributes of a handle range page by page, each page from behind the last attribute of the one before.
    /// Every attribute has to lie behind the ones before it, so a discovery always ends. Peers may answer past the end of
    /// the range; what lies there is not part of it
    /// </summary>
    /// <param name="start"> The first handle of the range </param>
    /// <param name="end"> The last handle of the range </param>
    /// <param name="createRequest"> Creates the request for the rest of the range, from the given handle on </param>
    /// <param name="readPage"> The attributes of an answer, in its order; the parsers reject an answer without any </param>
    /// <param name="gattRequest"> The discovery </param>
    /// <returns> The attributes, in handle order </returns>
    /// <exception cref="OperationCanceledException"> The caller gave up before the discovery was complete </exception>
    /// <exception cref="BleException"> An answer is malformed </exception>
    public async Task<IReadOnlyList<DiscoveredAttribute>> DiscoverAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(
        ushort start,
        ushort end,
        Func<ushort, TRequest> createRequest,
        Func<TResponse, IEnumerable<DiscoveredAttribute>> readPage,
        GattRequest gattRequest
    )
        where TRequest : IAttPdu, IBinaryWritable
        where TResponse : struct, IAttPdu, IBinaryReadable<TResponse>
    {
        List<DiscoveredAttribute> attributes = [];
        // Wider than a handle, so it can get past the last one, 0xFFFF
        int next = start;
        while (next <= end)
        {
            if (gattRequest.IsAbandoned)
                throw new OperationCanceledException("The discovery was abandoned");
            TRequest request = createRequest((ushort)next);
            TResponse? page = await QueryUnlessAsync<TRequest, TResponse>(
                    request,
                    AttErrorCode.AttributeNotFoundError,
                    gattRequest
                )
                .ConfigureAwait(false);
            if (page is not { } response)
                break;
            foreach (DiscoveredAttribute attribute in readPage(response))
            {
                if (attribute.Handle > end)
                    return attributes;
                if (attribute.Handle < next || attribute.EndHandle < attribute.Handle)
                {
                    throw MalformedAnswer(
                        request.OpCode,
                        $"handles 0x{attribute.Handle:X4} to 0x{attribute.EndHandle:X4} do not continue the discovery at 0x{next:X4}"
                    );
                }
                attributes.Add(attribute);
                next = attribute.EndHandle + 1;
            }
        }
        return attributes;
    }

    /// <summary> The peer broke the protocol in its answer. Only the request fails: the next one gets an answer of its own </summary>
    public static BleException MalformedAnswer(AttOpCode requestOpCode, string reason) =>
        new($"The peer's answer to {requestOpCode} is malformed: {reason}");

    /// <summary> The peer refused a request </summary>
    public static GattException Failed(AttOpCode requestOpCode, AttErrorRsp error) =>
        new((GattProtocolStatus)error.ErrorCode, $"The peer answered {requestOpCode} with {error.ErrorCode}");

    /// <summary> Like <see cref="QueryAsync{TRequest,TResponse}"/>, but leaves it to the caller what an ATT error means </summary>
    public async Task<AttResponse<TResponse>> SendAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TRequest request, GattRequest gattRequest)
        where TRequest : IAttPdu, IBinaryWritable
        where TResponse : struct, IAttPdu, IBinaryReadable<TResponse>
    {
        gattRequest.HandOffToken.ThrowIfCancellationRequested();
        var pending = new PendingResponse<TResponse>(request.OpCode, gattRequest);
        lock (_lock)
        {
            if (_ended is not null)
                throw new BleException("The link is down", _ended);
            _pending = pending;
        }
        // The answer is awaited before the request leaves, so an early answer cannot be missed
        using IDisposable subscription = _connection.Assembler.Subscribe(pending);
        try
        {
            // The transaction counts as sent once the controller has a buffer for it; until then the caller may cancel
            await _connection
                .SendGattPacketAsync(request, gattRequest.OnTransactionSent, gattRequest.HandOffToken)
                .ConfigureAwait(false);
            return await pending.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_pending, pending))
                    _pending = null;
            }
        }
    }

    /// <summary> The link ended: the waiting request fails and no new one starts </summary>
    public void End(Exception reason)
    {
        IPendingResponse? pending;
        lock (_lock)
        {
            _ended ??= reason;
            pending = _pending;
            _pending = null;
        }
        pending?.Fail(new BleException("The link went down while waiting for an answer", reason));
    }
}
