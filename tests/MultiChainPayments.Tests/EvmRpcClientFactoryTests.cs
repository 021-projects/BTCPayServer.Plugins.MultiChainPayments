using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class EvmRpcClientFactoryTests
{
    [Fact]
    public void ReusesClientsEnforcesServerLimitAndEvictsIdleClients()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-30T00:00:00Z"));
        using var factory = new EvmRpcClientFactory(
            new RpcUrlPolicy(),
            NullLoggerFactory.Instance,
            new EvmRpcOptions { MaxCachedClients = 1 },
            time);
        var firstUrl = new Uri("https://one.example/rpc");
        var secondUrl = new Uri("https://two.example/rpc");

        using var firstClient = factory.Acquire(firstUrl);
        using var firstAgain = factory.Acquire(firstUrl);
        Assert.Same(firstClient.Value, firstAgain.Value);
        Assert.Throws<ChainRpcUnavailableException>(() => factory.Acquire(secondUrl));

        time.Advance(TimeSpan.FromMinutes(11));
        using var secondClient = factory.Acquire(secondUrl);
        using var secondAgain = factory.Acquire(secondUrl);

        Assert.NotSame(firstClient.Value, secondClient.Value);
        Assert.Same(secondClient.Value, secondAgain.Value);
    }
}
