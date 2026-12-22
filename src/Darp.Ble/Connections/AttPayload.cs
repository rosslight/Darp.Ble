namespace Darp.Ble.Connections;

/// <summary> How long a value one write or one notification carries </summary>
internal static class AttPayload
{
    /// <summary> The longest value an attribute may have, whatever the MTU (Core spec, Vol 3 Part F, 3.2.9) </summary>
    public const int MaxValueLength = 512;

    /// <summary> What comes before the value: the opcode and the attribute handle </summary>
    private const int HeaderLength = 3;

    /// <summary> The longest value at an MTU; a large one has room for more than an attribute may hold </summary>
    public static int MaxLength(int mtu) => Math.Min(mtu - HeaderLength, MaxValueLength);
}
