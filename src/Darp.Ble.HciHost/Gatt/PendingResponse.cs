using System.Runtime.CompilerServices;
using Darp.Ble.Backends;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload.Att;
using Darp.Utils.Messaging;

namespace Darp.Ble.HciHost.Gatt;

/// <summary>
/// Waits for the answer of one ATT request: its response or an error response for its opcode. An answer that cannot be
/// read fails the request; the transaction is over all the same, so the link can carry the next one. What arrives before
/// the request was sent answers nothing: a transaction starts with its request (Core spec Vol 3 Part F 3.3.3)
/// </summary>
internal sealed partial class PendingResponse<TResponse>(AttOpCode requestOpCode, GattRequest gattRequest)
    : IPendingResponse
    where TResponse : IAttPdu
{
    private readonly AttOpCode _requestOpCode = requestOpCode;
    private readonly GattRequest _gattRequest = gattRequest;
    private readonly TaskCompletionSource<AttResponse<TResponse>> _answer = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // The sending thread sets it before the request reaches the transport, so before the read loop can get its answer
    private volatile bool _isSent;

    public Task<AttResponse<TResponse>> Task => _answer.Task;

    /// <summary> The controller has a buffer for the request, which goes to the transport next </summary>
    public void OnSent()
    {
        _isSent = true;
        _gattRequest.OnTransactionSent();
    }

    public void Fail(Exception exception)
    {
        _answer.TrySetException(exception);
        // Nobody awaits the answer of a request that never left; reading the exception marks it as observed
        _ = _answer.Task.Exception;
    }

    [MessageSink]
    private void OnPdu<T>(T pdu)
        where T : allows ref struct
    {
        AttResponse<TResponse> answer;
        if (typeof(T) == typeof(TResponse))
        {
            answer = AttResponse<TResponse>.Ok(Unsafe.As<T, TResponse>(ref pdu));
        }
        else if (typeof(T) == typeof(AttErrorRsp))
        {
            AttErrorRsp error = Unsafe.As<T, AttErrorRsp>(ref pdu);
            if (error.RequestOpCode != _requestOpCode)
                return;
            answer = AttResponse<TResponse>.Fail(error);
        }
        else
        {
            return;
        }
        if (!_isSent || _answer.Task.IsCompleted)
            return;
        _gattRequest.OnTransactionAnswered();
        _answer.TrySetResult(answer);
    }

    /// <summary> The assembler passes a PDU on as it is when it cannot read it </summary>
    [MessageSink]
    private void OnUnreadPdu(L2CapPdu pdu)
    {
        if (pdu.ChannelId is not 0x0004 || pdu.Pdu.Length == 0 || !_isSent || _answer.Task.IsCompleted)
            return;
        var opCode = (AttOpCode)pdu.Pdu[0];
        if (opCode != TResponse.ExpectedOpCode && opCode is not AttOpCode.ATT_ERROR_RSP)
            return;
        // As far as an error response can be read, it has to name this request
        if (opCode is AttOpCode.ATT_ERROR_RSP && pdu.Pdu.Length > 1 && (AttOpCode)pdu.Pdu[1] != _requestOpCode)
            return;
        _gattRequest.OnTransactionAnswered();
        Fail(AttClient.MalformedAnswer(_requestOpCode, $"the {opCode} of {pdu.Pdu.Length} bytes cannot be read"));
    }
}
