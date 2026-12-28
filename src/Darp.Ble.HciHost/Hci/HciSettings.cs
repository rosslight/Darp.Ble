namespace Darp.Ble.Hci;

/// <summary> General settings applied to the <see cref="HciDevice"/> </summary>
internal sealed record HciSettings
{
    /// <summary> The default settings to be used </summary>
    public static HciSettings Default { get; } = new();

    /// <summary> How long the controller may take to answer a command it got; afterwards the session is over. Default: 5 s </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
