using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class EvmEndpointFactoryTests
{
    [Fact]
    public void EvictedReadersReleaseRpcLeasesAfterEndpointsAreDisposed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-30T00:00:00Z"));
        var rpcFactory = new TrackingRpcClientFactory(new FakeEvmRpcClient());
        using var endpoints = new EvmEndpointFactory(rpcFactory, time);

        var first = endpoints.Create(new Uri("https://rpc.example"), 100, "first");
        var second = endpoints.Create(new Uri("https://rpc.example"), 100, "second");
        Assert.Equal(4, rpcFactory.ActiveLeases);

        time.Advance(TimeSpan.FromMinutes(11));
        var third = endpoints.Create(new Uri("https://rpc.example"), 100, "third");
        Assert.Equal(6, rpcFactory.ActiveLeases);

        first.Dispose();
        second.Dispose();
        Assert.Equal(2, rpcFactory.ActiveLeases);

        endpoints.Dispose();
        Assert.Equal(2, rpcFactory.ActiveLeases);
        third.Dispose();
        Assert.Equal(0, rpcFactory.ActiveLeases);
    }

    private sealed class TrackingRpcClientFactory(IEvmRpcClient client) : IEvmRpcClientFactory
    {
        private int _activeLeases;

        public int ActiveLeases => Volatile.Read(ref _activeLeases);

        public IEvmRpcClientLease Acquire(
            Uri endpoint,
            IReadOnlyList<KeyValuePair<string, string>>? headers = null) => new TrackingLease(this, client);

        private sealed class TrackingLease : IEvmRpcClientLease
        {
            private readonly TrackingRpcClientFactory _factory;
            private readonly IEvmRpcClient _client;
            private int _disposed;

            public TrackingLease(TrackingRpcClientFactory factory, IEvmRpcClient client)
            {
                _factory = factory;
                _client = client;
                Interlocked.Increment(ref factory._activeLeases);
            }

            public IEvmRpcClient Value => _client;

            public IEvmRpcClientLease Clone()
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                return new TrackingLease(_factory, _client);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref _factory._activeLeases);
            }
        }
    }
}
