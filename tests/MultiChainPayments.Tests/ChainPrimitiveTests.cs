using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ChainPrimitiveTests
{
    [Fact]
    public void BuiltInChainHasUniqueKeysAndPaymentMethodIds()
    {
        var chains = BuiltInChains.All;
        var keys = chains.Select(chain => chain.Key.Value).ToList();
        var nativeIds = chains.Select(chain => chain.PaymentMethodIdFor(chain.Native.Code)).ToList();

        Assert.Equal("ethereum", BuiltInChains.Ethereum.Key.Value);
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(nativeIds.Count, nativeIds.Distinct(StringComparer.Ordinal).Count());
        Assert.All(chains, chain =>
        {
            Assert.True(chain.NetworkId > 0);
            Assert.True(chain.Timing.BlockTime > TimeSpan.Zero);
            Assert.True(chain.Timing.DefaultConfirmations > 0);
        });
    }

    [Fact]
    public void RegistryDeduplicatesEnabledChainsAndExcludesDisabledChains()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "ethereum, ETHEREUM"
            })
            .Build();

        var registry = ChainRegistry.From(configuration);

        Assert.Single(registry.Chains);
        Assert.Equal(1UL, registry.Get(new ChainKey("ethereum")).NetworkId);
        Assert.Throws<KeyNotFoundException>(() => registry.Get(new ChainKey("not-enabled")));
    }

    [Fact]
    public void ChainOptionsDerivePollingAndCatchUpBlocksFromBlockTime()
    {
        var options = ChainOptions.From(new ConfigurationBuilder().Build(), BuiltInChains.Ethereum);

        Assert.Equal(25, options.GracePollBlocks);
        Assert.Equal(5, options.TokenSafetyPollBlocks);
        Assert.Equal(200, options.MulticallChunkSize);
        Assert.Equal(30, options.CatchUpScanBlocks);
        Assert.Equal(BuiltInChains.Ethereum.Timing.BlockTime, options.BlockPollInterval);
    }

    [Fact]
    public void ChainOptionsUseEachChainsDefaultDeploymentWhenNoOverridesAreConfigured()
    {
        var configuration = new ConfigurationBuilder().Build();

        foreach (var chain in BuiltInChains.All)
        {
            var options = ChainOptions.From(configuration, chain);

            Assert.NotNull(chain.DefaultDeployment);
            Assert.Equal(chain.DefaultDeployment, options.Deployment);
        }
    }

    [Fact]
    public void ChainOptionsUseConfiguredDeploymentWhenBothValuesAreProvided()
    {
        const string factory = "0x2222222222222222222222222222222222222222";
        const string initCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = factory,
                ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = initCodeHash
            })
            .Build();

        var options = ChainOptions.From(configuration, BuiltInChains.Ethereum);

        Assert.Equal(new VaultDeployment(factory, initCodeHash), options.Deployment);
    }

    [Theory]
    [InlineData("0x2222222222222222222222222222222222222222", null)]
    [InlineData(null, "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ChainOptionsRejectPartialDeploymentOverrides(string? factory, string? initCodeHash)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = factory,
                ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = initCodeHash
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(
            () => ChainOptions.From(configuration, BuiltInChains.Ethereum));

        Assert.Contains("BTCPAY_MCPAY_ETHEREUM_FACTORY", exception.Message);
        Assert.Contains("BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH", exception.Message);
    }

    [Fact]
    public void ChainOptionsAllowPerChainPollingAndRpcChunkOverrides()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_TOKEN_SAFETY_POLL_BLOCKS"] = "9",
            ["BTCPAY_MCPAY_ETHEREUM_MULTICALL_CHUNK"] = "80",
            ["BTCPAY_MCPAY_ETHEREUM_CATCH_UP_SCAN_BLOCKS"] = "500"
        }).Build();

        var options = ChainOptions.From(configuration, BuiltInChains.Ethereum);

        Assert.Equal(9, options.TokenSafetyPollBlocks);
        Assert.Equal(80, options.MulticallChunkSize);
        Assert.Equal(500, options.CatchUpScanBlocks);
    }

    [Theory]
    [InlineData("ethereum", "ETH-ETHEREUM")]
    [InlineData("ETHEREUM", "ETH-ETHEREUM")]
    [InlineData("bsc", "BNB-BSC")]
    [InlineData("BSC", "BNB-BSC")]
    public void PaymentMethodIdsRemainChainScoped(string key, string expected)
    {
        var chain = BuiltInChains.All.Single(item =>
            string.Equals(item.Key.Value, key, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expected, chain.PaymentMethodIdFor(chain.Native.Code));
    }

    [Theory]
    [InlineData("0x52908400098527886E0F7030069857D2E4169EE7")]
    [InlineData("0x8617E340B3D01FA5F11F306F4090FD50E238070D")]
    [InlineData("0xde709f2102306220921060314715629080e2fb77")]
    [InlineData("0x27b1fdb04752bbc536007a920d24acb045561c26")]
    public void AddressCodecAcceptsEip55AndUniformCase(string address)
    {
        Assert.True(EvmAddressCodec.Instance.TryParse(address, out var canonical, out _));
        Assert.Equal(address.ToLowerInvariant(), canonical);
    }

    [Fact]
    public void AddressCodecRejectsBadChecksumsLengthsAndZeroWallet()
    {
        Assert.False(EvmAddressCodec.Instance.TryParse(
            "0x52908400098527886E0F7030069857D2E4169Ee7", out _, out var checksumError));
        Assert.Contains("checksum", checksumError);
        Assert.False(EvmAddressCodec.Instance.TryParse("0x1234", out _, out _));
        Assert.False(EvmAddressCodec.Instance.TryParseWallet(
            EvmAddressCodec.Instance.ZeroAddress, out _, out var zeroError));
        Assert.Contains("zero address", zeroError);
    }

    [Fact]
    public void Create2DeriverMatchesEip1014ReferenceVector()
    {
        const string zero = "0x0000000000000000000000000000000000000000";
        const string initCodeHash = "0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a";

        var address = new Create2Deriver(0xff, EvmAddressCodec.Instance)
            .Predict(new VaultDeployment(zero, initCodeHash), zero, 0);

        Assert.Equal("0x4d1a2e2bb4f88f0250f26ffff098b0b30b26bf38", address);
    }

    [Fact]
    public void Create2RangeMatchesRepeatedPredictionAndAcceptsLongBoundary()
    {
        const string receiver = "0x1111111111111111111111111111111111111111";
        const string factory = "0x2222222222222222222222222222222222222222";
        const string initCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var deriver = new Create2Deriver(0xff, EvmAddressCodec.Instance);
        var deployment = new VaultDeployment(factory, initCodeHash);

        var range = deriver.PredictRange(deployment, receiver, long.MaxValue - 2, 3);

        Assert.Equal(3, range.Count);
        Assert.Equal(Enumerable.Range(0, 3)
            .Select(i => deriver.Predict(deployment, receiver, long.MaxValue - 2 + i)), range);
        Assert.Throws<ArgumentOutOfRangeException>(() => deriver.Predict(deployment, receiver, -1));
        Assert.Throws<ArgumentException>(() =>
            deriver.Predict(new VaultDeployment(factory, "0x01"), receiver, 0));
    }

    [Theory]
    [InlineData("transfer(address,uint256)", "a9059cbb")]
    [InlineData("balanceOf(address)", "70a08231")]
    [InlineData("aggregate3((address,bool,bytes)[])", "82ad56cb")]
    public void SolidityAbiSelectorsMatchKnownValues(string signature, string expected)
    {
        Assert.Equal(expected, Convert.ToHexString(SolidityAbi.Selector(signature)).ToLowerInvariant());
    }

    [Fact]
    public void SolidityAbiPadsWordsAndRejectsOverflowOrTruncatedInput()
    {
        var word = SolidityAbi.Word(new BigInteger(1));
        Assert.Equal(32, word.Length);
        Assert.Equal(1, word[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => SolidityAbi.Word(BigInteger.MinusOne));
        Assert.Throws<OverflowException>(() => SolidityAbi.Word(BigInteger.One << 256));
        Assert.Throws<FormatException>(() => SolidityAbi.ReadUint(new byte[31], 0));
        var tooLargeOffset = new byte[32];
        tooLargeOffset[28] = 0x80;
        Assert.Throws<FormatException>(() => SolidityAbi.ReadInt(tooLargeOffset, 0));
        Assert.Throws<FormatException>(() => SolidityAbi.FromHex("0x123"));
    }

    [Theory]
    [InlineData(0, "123", "123")]
    [InlineData(6, "1.234567", "1234567")]
    [InlineData(8, "0.00000001", "1")]
    [InlineData(18, "1.25", "1250000000000000000")]
    [InlineData(28, "0.0000000000000000000000000001", "1")]
    public void BaseUnitConverterRoundTripsSupportedPrecision(int decimals, string amount, string units)
    {
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(BigInteger.Parse(units), BaseUnitConverter.ToUnitsCeiling(value, decimals));
        Assert.True(BaseUnitConverter.TryToDecimal(BigInteger.Parse(units), decimals, out var converted));
        Assert.Equal(value, converted);
    }

    [Fact]
    public void BaseUnitConverterCeilsAndRejectsUnrepresentableValues()
    {
        Assert.Equal(BigInteger.One, BaseUnitConverter.ToUnitsCeiling(0.0000001m, 6));
        Assert.False(BaseUnitConverter.TryToDecimal(BigInteger.Parse("79228162514264337593543950336"), 0, out _));
        Assert.False(BaseUnitConverter.TryToDecimal(BigInteger.MinusOne, 8, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => BaseUnitConverter.ToUnitsCeiling(-1m, 6));
    }
}
