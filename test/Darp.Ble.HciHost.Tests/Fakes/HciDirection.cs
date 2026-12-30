namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> The direction an <see cref="HciMessage"/> is sent </summary>
internal enum HciDirection
{
    /// <summary> The <see cref="HciMessage"/> was sent from the host to the controller </summary>
    HostToController,

    /// <summary> The <see cref="HciMessage"/> was sent from the controller to the host </summary>
    ControllerToHost,
}
