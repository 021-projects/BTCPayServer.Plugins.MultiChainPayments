using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using Newtonsoft.Json.Linq;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class PaymentJsonGoldenTests
{
    [Theory]
    [InlineData("config-native.json", "config")]
    [InlineData("config-token.json", "config")]
    [InlineData("prompt-native.json", "prompt")]
    [InlineData("prompt-token.json", "prompt")]
    [InlineData("payment-native.json", "payment")]
    [InlineData("payment-token.json", "payment")]
    public void PaymentPayloadsKeepTheirSerializedPropertyNames(string goldenFile, string payloadKind)
    {
        var serializer = BlobSerializer.CreateSerializer().Serializer;
        object payload = payloadKind switch
        {
            "config" => new ChainPaymentMethodConfig
            {
                Wallet = "0x1111111111111111111111111111111111111111",
                NetworkId = 1UL,
                RpcUrl = "https://rpc.example",
                RequiredConfirmations = 14
            },
            "prompt" => new ChainPaymentPromptDetails
            {
                Factory = "0x2222222222222222222222222222222222222222",
                NetworkId = 1UL,
                Index = 7,
                Contract = goldenFile.Contains("token", StringComparison.Ordinal)
                    ? "0x3333333333333333333333333333333333333333"
                    : null,
                Currency = goldenFile.Contains("token", StringComparison.Ordinal) ? "USDC" : "ETH",
                Divisibility = 8,
                RealDivisibility = 6
            },
            "payment" => new VaultPaymentData
            {
                Address = "0x4444444444444444444444444444444444444444",
                NetworkId = 1UL,
                Asset = goldenFile.Contains("token", StringComparison.Ordinal)
                    ? "0x3333333333333333333333333333333333333333"
                    : "native",
                PaymentMethodId = goldenFile.Contains("token", StringComparison.Ordinal)
                    ? "USDC-ETH"
                    : "ETH-ETH",
                Currency = goldenFile.Contains("token", StringComparison.Ordinal) ? "USDC" : "ETH",
                Divisibility = 8,
                RealDivisibility = 6,
                Ordinal = 2,
                Amount = "1000000",
                PreviousBalance = "0",
                BalanceAfter = "1000000",
                SeenBlock = 101,
                SeenBlockHash = "0xblock",
                TxHash = "0xtx",
                TxLookupDone = true
            },
            _ => throw new ArgumentOutOfRangeException(nameof(payloadKind))
        };
        var actual = JObject.FromObject(payload, serializer);
        var goldenPath = Path.Combine(AppContext.BaseDirectory, "Golden", goldenFile);
        var expected = JObject.Parse(File.ReadAllText(goldenPath));

        Assert.True(JToken.DeepEquals(expected, actual), $"Serialized payload differed from {goldenFile}.");
    }

    [Fact]
    public void LegacyEthAssetKeyStillResolvesToNative()
    {
        Assert.True(BTCPayServer.Plugins.MultiChainPayments.Chains.AssetId
            .FromKey("ETH", EvmAddressCodec.Instance).IsNative);
    }
}
