using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class CircuitBreakerTests
{
    [Fact]
    public void OpensAtThresholdAllowsSingleProbeAndResetsAfterSuccess()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var breaker = new CircuitBreaker(2, TimeSpan.FromMinutes(1), time);

        Assert.True(breaker.TryEnter());
        breaker.OnFailure();
        Assert.True(breaker.TryEnter());
        breaker.OnFailure();
        Assert.True(breaker.IsOpen);
        Assert.False(breaker.TryEnter());

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(breaker.TryEnter());
        Assert.False(breaker.TryEnter());
        breaker.OnSuccess();

        Assert.False(breaker.IsOpen);
        Assert.True(breaker.TryEnter());
    }
}
