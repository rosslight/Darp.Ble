using Darp.Ble.Gatt;
using Shouldly;

namespace Darp.Ble.Tests.Gatt;

public sealed class AesCmacTests
{
    private const string Key128 = "2b7e151628aed2a6abf7158809cf4f3c";
    private const string Key256 = "603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4";

    /// <summary> The test vectors of https://www.rfc-editor.org/rfc/rfc4493.html#section-4, and one of NIST SP 800-38B </summary>
    [Theory]
    [InlineData(Key128, 0, "bb1d6929e95937287fa37d129b756746")]
    [InlineData(Key128, 16, "070a16b46b4d4144f79bdd9dd04a287c")]
    [InlineData(Key128, 40, "dfa66747de9ae63030ca32611497c827")]
    [InlineData(Key128, 64, "51f0bebf7e3b9d92fc49741779363cfe")]
    // The first sub key of about every other key is reduced; that of the RFC's key is not
    [InlineData(Key256, 0, "028962f61b7bf89efc6b551f4667d983")]
    public void Encrypt_ReturnsTheCodeOfTheMessage(string key, int messageLength, string expected)
    {
        byte[] message = Convert.FromHexString(
            "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51"
                + "30c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710"
        );
        using var cmac = new AesCmac(Convert.FromHexString(key));

        cmac.Encrypt(message[..messageLength]).ShouldBe(Convert.FromHexString(expected));
    }
}
