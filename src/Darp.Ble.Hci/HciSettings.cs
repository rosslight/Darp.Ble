namespace Darp.Ble.Hci;

/// <summary> General settings applied to the <see cref="HciDevice"/> </summary>
public sealed record HciSettings
{
    /// <summary> The default settings to be used </summary>
    public static HciSettings Default { get; } = new();

    /// <summary> How long to wait for the controller to answer a command, including the wait for the command slot. Default: 5 s </summary>
    /// <remarks>
    /// A command may take longer when an earlier one of the same kind got no answer although the controller takes commands
    /// again. It is held back until that answer comes or counts as lost, and its timeout is extended once by the longest
    /// this may take: usually half a command timeout, at most one and a half. Once it is sent, its answer still has to
    /// come within its own timeout
    /// </remarks>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
