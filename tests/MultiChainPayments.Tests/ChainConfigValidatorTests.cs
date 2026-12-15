using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ChainConfigValidatorTests
{
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private const string EnvironmentFactory = "0x3333333333333333333333333333333333333333";
    private const string InitCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task ValidationUsesEnvironmentFactoryFromServerConfiguration()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = EnvironmentFactory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        var simulator = new ChainSimulator();
        simulator.SetAccountKind(EnvironmentFactory, AccountKind.Contract);
        var family = new SimulatedEvmFamily(simulator);
        var validator = new ChainConfigValidator(
            new ChainFamilyRegistry([family]),
            new RpcUrlPolicy(allowLoopbackHttp: true),
            new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]));
        var previous = new ChainPaymentMethodConfig { Wallet = Wallet };
        var input = new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            RpcUrl = "http://localhost",
            RequiredConfirmations = 0
        };

        var result = await validator.Validate(
            chain, "store", input, previous, "Authorization: Bearer token:part", ct);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(error => error.Message)));
        Assert.Equal(EnvironmentFactory, result.Factory);
        Assert.Equal("Bearer token:part", Assert.Single(result.RpcHeaders.Headers).Value);
        Assert.Equal("Bearer token:part", Assert.Single(family.LastRpcHeaders!).Value);
    }

    [Fact]
    public async Task InvalidRpcUrlKeepsOtherValidatedSettingsAvailable()
    {
        var chain = BuiltInChains.Ethereum;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = EnvironmentFactory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        var validator = new ChainConfigValidator(
            new ChainFamilyRegistry([new SimulatedEvmFamily(new ChainSimulator())]),
            new RpcUrlPolicy(allowLoopbackHttp: true),
            new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]));
        var previous = new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            RpcUrl = "http://localhost"
        };
        var input = new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            RpcUrl = "not a valid URL",
            RequiredConfirmations = 12
        };

        var result = await validator.Validate(chain, "store", input, previous);

        Assert.False(result.IsValid);
        Assert.Equal(nameof(ChainPaymentMethodConfig.RpcUrl), Assert.Single(result.Errors).Field);
        Assert.NotNull(result.Config);
        Assert.Equal(Wallet, result.Config.Wallet);
        Assert.Equal("http://localhost", result.Config.RpcUrl);
        Assert.Equal(12, result.Config.RequiredConfirmations);
        Assert.Equal(EnvironmentFactory, result.Factory);
    }

    [Fact]
    public async Task UnchangedRpcUrlSkipsRpcValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = EnvironmentFactory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        var simulator = new ChainSimulator();
        var validator = new ChainConfigValidator(
            new ChainFamilyRegistry([new SimulatedEvmFamily(simulator)]),
            new RpcUrlPolicy(allowLoopbackHttp: true),
            new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]));
        var previous = new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            RpcUrl = "http://localhost"
        };
        var input = new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            RpcUrl = previous.RpcUrl,
            RequiredConfirmations = 12
        };

        var result = await validator.Validate(chain, "store", input, previous, ct: ct);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(error => error.Message)));
        Assert.Equal(previous.RpcUrl, result.Config?.RpcUrl);
        Assert.Equal(12, result.Config?.RequiredConfirmations);
        Assert.Empty(simulator.OperationCounts);
    }
}
