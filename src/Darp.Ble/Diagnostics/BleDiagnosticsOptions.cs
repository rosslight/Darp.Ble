namespace Darp.Ble.Diagnostics;

/// <summary> What the library's logs and spans may contain, independent of the log level </summary>
public sealed class BleDiagnosticsOptions
{
    internal BleDiagnosticsOptions() { }

    /// <summary> Whether logs and spans carry the addresses of peers; on by default, as test and service tools need them </summary>
    /// <remarks>
    /// When off, what may contain an address is left out too: the bytes of packets, and exceptions, of which spans only name
    /// the type. What the app catches stays whole
    /// </remarks>
    public bool IncludeAddresses { get; set; } = true;
}
