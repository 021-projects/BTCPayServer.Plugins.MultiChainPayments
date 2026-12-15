using System.Collections.Generic;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ChainRegistryTests
{
    [Fact]
    public void DefaultsToEveryBuiltInChain()
    {
        var registry = ChainRegistry.From(new ConfigurationBuilder().Build());

        Assert.Equal(BuiltInChains.All.Select(chain => chain.Key), registry.Chains.Select(chain => chain.Key));
    }

    [Fact]
    public void BscCanBeEnabledAndItsNetworkIdOverriddenByConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "ethereum,bsc",
                ["BTCPAY_MCPAY_BSC_NETWORK_ID"] = "97"
            })
            .Build();

        var registry = ChainRegistry.From(configuration);
        var bnb = registry.Get(new ChainKey("bsc"));

        Assert.Equal(97UL, bnb.NetworkId);
        Assert.Equal("BNB", bnb.Native.Code);
        Assert.Equal("BNB-BSC", bnb.PaymentMethodIdFor(bnb.Native.Code));
    }

    [Fact]
    public void EthereumNetworkIdCanBeOverriddenByConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_NETWORK_ID"] = "31337"
            })
            .Build();

        var registry = ChainRegistry.From(configuration);

        Assert.Equal(31337UL, registry.Get(new ChainKey("ethereum")).NetworkId);
    }

    [Fact]
    public void TronCanBeSelectedFromBuiltInChainRegistry()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "tron"
            })
            .Build();

        var chain = ChainRegistry.From(configuration).Get(new ChainKey("tron"));

        Assert.Equal(ChainFamily.Tvm, chain.Family);
        Assert.Equal("TRX", chain.Native.Code);
        Assert.Equal(728126428UL, chain.NetworkId);
    }

    [Fact]
    public void BscAndTronCanStartWithoutEthereum()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "bsc,tron"
            })
            .Build();

        var registry = ChainRegistry.From(configuration);
        var options = registry.Chains.Select(chain => ChainOptions.From(configuration, chain)).ToArray();

        Assert.Equal(2, registry.Chains.Count);
        Assert.DoesNotContain(registry.Chains, chain => chain.Key == BuiltInChains.Ethereum.Key);
        Assert.Equal(56UL, registry.Get(new ChainKey("bsc")).NetworkId);
        Assert.Equal(728126428UL, registry.Get(new ChainKey("tron")).NetworkId);
        Assert.Equal(2, options.Length);
        Assert.Equal(15, registry.Get(new ChainKey("bsc")).Timing.DefaultConfirmations);
        Assert.Equal(20, registry.Get(new ChainKey("tron")).Timing.DefaultConfirmations);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("not-a-chain-id")]
    [InlineData("18446744073709551616")]
    public void InvalidEthereumNetworkIdIsRejected(string networkId)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_NETWORK_ID"] = networkId
            })
            .Build();

        var exception = Assert.Throws<System.InvalidOperationException>(
            () => ChainRegistry.From(configuration));

        Assert.Contains("BTCPAY_MCPAY_ETHEREUM_NETWORK_ID", exception.Message);
    }
}
