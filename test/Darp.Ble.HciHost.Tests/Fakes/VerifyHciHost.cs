namespace Darp.Ble.HciHost.Tests.Fakes;

internal static class VerifyHciHost
{
    public static void Initialize() =>
        VerifierSettings.AddExtraSettings(serializer => serializer.Converters.Add(new HciMessageConverter()));
}
