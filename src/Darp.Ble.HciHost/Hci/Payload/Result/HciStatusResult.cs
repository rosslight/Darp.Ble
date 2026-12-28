using Darp.BinaryObjects;

namespace Darp.Ble.Hci.Payload.Result;

/// <summary> A Command Complete whose only return parameter is the status </summary>
[BinaryObject]
internal readonly partial record struct HciStatusResult(HciCommandStatus Status) : ICommandStatusResult;
