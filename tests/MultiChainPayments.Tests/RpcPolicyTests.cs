using System.Net;
using System.Net.Http;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class RpcPolicyTests
{
    [Theory]
    [InlineData("http://rpc.example.com", false)]
    [InlineData("https://user:secret@rpc.example.com", false)]
    [InlineData("https://localhost:8545", false)]
    [InlineData("https://127.0.0.1:8545", false)]
    [InlineData("https://10.0.0.2", false)]
    [InlineData("https://169.254.169.254", false)]
    [InlineData("https://100.64.0.1", false)]
    [InlineData("https://rpc.internal", false)]
    [InlineData("https://rpc.local", false)]
    [InlineData("https://node.localhost", false)]
    public void RpcUrlPolicyRejectsUnsafeUrls(string url, bool allowLoopback)
    {
        Assert.False(new RpcUrlPolicy(allowLoopback).TryValidate(url, out _, out _));
    }

    [Theory]
    [InlineData("https://example.com", false)]
    [InlineData("http://127.0.0.1:8545", true)]
    [InlineData("http://localhost:8545", true)]
    public void RpcUrlPolicyAllowsHttpsAndExplicitLoopbackDevelopment(
        string url, bool allowLoopback)
    {
        Assert.True(new RpcUrlPolicy(allowLoopback).TryValidate(url, out _, out _));
    }

    [Theory]
    [InlineData("192.168.1.1")]
    [InlineData("172.31.0.1")]
    [InlineData("100.100.0.1")]
    [InlineData("198.51.100.2")]
    [InlineData("203.0.113.1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    public void RpcUrlPolicyBlocksPrivateAndReservedAddresses(string address)
    {
        Assert.True(RpcUrlPolicy.IsBlocked(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task ResolvedPublicAddressAndMalformedHostAreHandled()
    {
        var policy = new RpcUrlPolicy();
        Assert.True(policy.TryValidate("https://8.8.8.8", out var publicIp, out _));
        Assert.True(await policy.ValidateResolvedAsync(publicIp, CancellationToken.None));

        Assert.True(policy.TryValidate("https://not-a-real-host.invalid", out var invalidHost, out _));
        Assert.False(await policy.ValidateResolvedAsync(invalidHost, CancellationToken.None));
        Assert.False(await policy.ValidateResolvedAsync(
            new Uri("https://169.254.169.254"), CancellationToken.None));
    }

    [Fact]
    public async Task ConnectCallbackRejectsPrivateDestinations()
    {
        var policy = new RpcUrlPolicy();
        using var handler = new SocketsHttpHandler { ConnectCallback = policy.ConnectGuardedAsync };
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://10.0.0.2:8545", TestContext.Current.CancellationToken));
    }
}
