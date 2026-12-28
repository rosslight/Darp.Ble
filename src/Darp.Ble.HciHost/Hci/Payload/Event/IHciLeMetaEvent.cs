namespace Darp.Ble.Hci.Payload.Event;

/// <summary> An LE Meta Event </summary>
/// <typeparam name="TEvent"> The type of the event </typeparam>
internal interface IHciLeMetaEvent<TEvent> : IHciEvent<TEvent>
    where TEvent : IHciEvent<TEvent>
{
#pragma warning disable CA1033
    static HciEventCode IHciEvent<TEvent>.EventCode => HciEventCode.HCI_LE_Meta;
#pragma warning restore CA1033
    /// <summary> Which LE meta event it is </summary>
    HciLeMetaSubEventType SubEventCode { get; }
}
