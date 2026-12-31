using Darp.Ble.Data;

namespace Darp.Ble.Gap;

/// <summary> The advertisement definition </summary>
public interface IGapAdvertisement : IEquatable<IGapAdvertisement>
{
    /// <summary> The Timestamp when the report was received </summary>
    DateTimeOffset Timestamp { get; }

    /// <summary> The type of the advertising event </summary>
    BleEventType EventType { get; }

    /// <summary> The address of the advertising device </summary>
    BleAddress Address { get; }

    /// <summary> Settings of the primary physical the advertising device used </summary>
    Physical PrimaryPhy { get; }

    /// <summary> Settings of the secondary physical the advertising device used </summary>
    Physical SecondaryPhy { get; }

    /// <summary>
    /// Value of the Advertising SID subfield in the ADI field of the PDU or,
    /// for scan responses, in the ADI field of the original scannable advertisement </summary>
    AdvertisingSId AdvertisingSId { get; }

    /// <summary> The Tx power of the advertising device </summary>
    TxPowerLevel TxPower { get; }

    /// <summary> The Rssi of the advertising device </summary>
    Rssi Rssi { get; }

    /// <summary> The interval of periodic advertisements </summary>
    PeriodicAdvertisingInterval PeriodicAdvertisingInterval { get; }

    /// <summary> The address of the device the advertisement is directed to </summary>
    BleAddress DirectAddress { get; }

    /// <summary> The data sections of the whole advertisement; an HCI controller may report it in several parts, which the backend joins </summary>
    AdvertisingData Data { get; }

    /// <summary> Whether the controller reported that the end of the data is missing. <see cref="Data"/> then lists the sections that arrived whole; its bytes also have the beginning of a section that was cut off </summary>
    /// <remarks> False when the backend is not told, as on Windows </remarks>
    bool IsDataTruncated { get; }
}

/// <summary> An advertisement with attached user data </summary>
/// <typeparam name="TUserData"> The user data </typeparam>
public interface IGapAdvertisement<out TUserData> : IGapAdvertisementWithUserData
{
    /// <summary> The data specified by the user and attached to the advertisement </summary>
    new TUserData UserData { get; }
}
