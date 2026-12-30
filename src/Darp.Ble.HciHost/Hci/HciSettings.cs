namespace Darp.Ble.Hci;

/// <summary> General settings applied to the <see cref="HciDevice"/> </summary>
internal sealed record HciSettings
{
    /// <summary> The default settings to be used </summary>
    public static HciSettings Default { get; } = new();

    /// <summary> How long the controller may take to answer a command it got; afterwards the session is over. Default: 2 s </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether logs and spans may name peers. When they may not, the fields and bytes of every packet stay out of them too,
    /// as those of many packets contain a peer's address. Default: true
    /// </summary>
    public bool IncludeAddresses { get; init; } = true;

    /// <summary> A peer's address, a packet or its bytes, as logs and spans may show them </summary>
    public object Shown(object content) => IncludeAddresses ? content : "<hidden>";

    /// <summary> An exception as logs may attach it; it may hold the bytes of a packet, so it is left out with the addresses </summary>
    public Exception? Exception(Exception exception) => IncludeAddresses ? exception : null;

    /// <summary> How logs and spans describe a failure: the message, or only the exception's type when addresses are left out </summary>
    public string Describe(Exception exception) => IncludeAddresses ? exception.Message : exception.GetType().Name;
}
