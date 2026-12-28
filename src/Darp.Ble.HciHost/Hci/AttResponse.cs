using Darp.Ble.Hci.Payload.Att;

namespace Darp.Ble.Hci;

/// <summary> A response to an ATT request </summary>
/// <typeparam name="T"> The type of response att data </typeparam>
internal readonly struct AttResponse<T>
    where T : IAttPdu
{
    private AttResponse(bool isError, T attValue, AttErrorRsp errorResponse)
    {
        IsError = isError;
        Value = attValue;
        Error = errorResponse;
    }

    /// <summary> The value if successful </summary>
    public T Value { get; }

    /// <summary> The error response failed </summary>
    public AttErrorRsp Error { get; }

    /// <summary> True, if the response was not successful </summary>
    public bool IsError { get; }

    /// <summary> Create a new successful AttResponse </summary>
    /// <param name="attResponse"> The att response </param>
    /// <returns> A succeeded att response </returns>
    public static AttResponse<T> Ok(T attResponse) => new(isError: false, attResponse, errorResponse: default);

    /// <summary> Create a failed AttResponse </summary>
    /// <param name="errorResponse"> The error response </param>
    /// <returns> A failed att respones </returns>
    public static AttResponse<T> Fail(AttErrorRsp errorResponse) => new(isError: true, default!, errorResponse);
}
