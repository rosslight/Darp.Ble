using Darp.BinaryObjects;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.Hci.Payload.Result;

/// <summary> The result of <see cref="HciReadLocalSupportedCommandsCommand"/> </summary>
/// <param name="Status"> The command status </param>
/// <param name="Bits0"> Supported Command Bits </param>
/// <param name="Bits1"> Supported Command Bits </param>
/// <param name="Bits2"> Supported Command Bits </param>
/// <param name="Bits3"> Supported Command Bits </param>
/// <param name="Bits4"> Supported Command Bits </param>
/// <param name="Bits5"> Supported Command Bits </param>
/// <param name="Bits6"> Supported Command Bits </param>
/// <param name="Bits7"> Supported Command Bits </param>
[BinaryObject]
internal readonly partial record struct HciReadLocalSupportedCommandsResult(
    HciCommandStatus Status,
    ulong Bits0,
    ulong Bits1,
    ulong Bits2,
    ulong Bits3,
    ulong Bits4,
    ulong Bits5,
    ulong Bits6,
    ulong Bits7
) : ICommandStatusResult;
