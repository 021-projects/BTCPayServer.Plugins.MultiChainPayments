using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class PaymentLinkTests
{
    private const string Destination = "0x1111111111111111111111111111111111111111";
    private const string Token = "0x2222222222222222222222222222222222222222";

    [Fact]
    public void Eip681NativeLinksHandleChainIdAndZeroAmount()
    {
        var chain = BuiltInChains.Ethereum;
        var asset = NativeAsset(chain);
        var builder = EvmFamily.Eip681LinkBuilder.Instance;

        Assert.Equal($"ethereum:{Destination.ToLowerInvariant()}@1",
            builder.Build(chain, asset, Destination, 1UL, BigInteger.Zero));
        Assert.Equal($"ethereum:{Destination.ToLowerInvariant()}@31337?value=1000000000000000000",
            builder.Build(chain, asset, Destination, 31337UL, BigInteger.Pow(10, 18)));
        Assert.Null(builder.Build(chain, asset, null, 1UL, BigInteger.One));
    }

    [Fact]
    public void Eip681TokenLinkUsesContractRecipientAndCeilingRoundedAmount()
    {
        var chain = BuiltInChains.Ethereum;
        var token = new AssetDescriptor(
            chain.Key, AssetId.FungibleToken(Token, EvmAddressCodec.Instance), "USDC", "USD Coin", "$",
            "USDC-ETH", 6, 6, null);
        var due = BaseUnitConverter.ToUnitsCeiling(1.0000001m, token.Decimals);

        var link = EvmFamily.Eip681LinkBuilder.Instance.Build(chain, token, Destination, 1UL, due);

        Assert.Equal(
            $"ethereum:{Token.ToLowerInvariant()}@1/transfer?address={Destination.ToLowerInvariant()}&uint256=1000001",
            link);
    }

    [Theory]
    [InlineData("0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("0xgggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg", false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public void EvmTransactionHashFormatValidatesHexHashes(string hash, bool expected)
    {
        Assert.Equal(expected, EvmFamily.EvmTxHashFormat.Instance.IsValid(hash));
    }

    [Fact]
    public void TransactionLinkProviderParsesPaymentIdsAndRequiresAnExplorerUrl()
    {
        var hash = "0x" + new string('a', 64);
        var provider = new ChainTransactionLinkProvider(
            "https://explorer.example/tx/{0}", EvmFamily.EvmTxHashFormat.Instance);
        var noExplorer = new ChainTransactionLinkProvider("", EvmFamily.EvmTxHashFormat.Instance);

        Assert.Equal($"https://explorer.example/tx/{hash}", provider.GetTransactionLink($"native:address:1:{hash}"));
        Assert.Null(provider.GetTransactionLink("native:address:1:not-a-hash"));
        Assert.Null(noExplorer.GetTransactionLink(hash));
    }

    private static AssetDescriptor NativeAsset(ChainDescriptor chain) =>
        new(chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
            chain.Native.Decimals, chain.Native.LogoDataUri);
}
