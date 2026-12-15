using System.Diagnostics;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using MultiChainPayments.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Nethereum.JsonRpc.Client;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ResilientExecutorTests
{
    [Fact]
    public async Task RetriesTransientFailures()
    {
        const string endpointValue = "https://rpc.example.com/secret/path?key=private";
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri(endpointValue), logs.CreateLogger(nameof(ResilientExecutor)),
            maxRetries: 2, TimeSpan.Zero, new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var calls = 0;

        var result = await executor.Execute(() =>
        {
            calls++;
            return calls < 3
                ? Task.FromException<int>(new ChainRpcException("temporary failure", transient: true))
                : Task.FromResult(27);
        }, CancellationToken.None);

        Assert.Equal(27, result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task UsesScopedRetryLimitAndRestoresDefault()
    {
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com"),
            logs.CreateLogger(nameof(ResilientExecutor)), maxRetries: 3, TimeSpan.Zero,
            new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var calls = 0;

        using (RpcExecutionPolicy.LimitRetries(1))
        {
            await Assert.ThrowsAsync<ChainRpcException>(() => executor.Execute<int>(() =>
            {
                calls++;
                return Task.FromException<int>(new ChainRpcException("temporary failure", transient: true));
            }, CancellationToken.None));
        }

        Assert.Equal(2, calls);

        await Assert.ThrowsAsync<ChainRpcException>(() => executor.Execute<int>(() =>
        {
            calls++;
            return Task.FromException<int>(new ChainRpcException("temporary failure", transient: true));
        }, CancellationToken.None));

        Assert.Equal(6, calls);
    }

    [Fact]
    public async Task ScopedTimeoutIncludesWaitingForTheEndpointThrottle()
    {
        using var logs = new LogCapture();
        var throttle = new AdaptiveRpcThrottle();
        throttle.OnRateLimited(TimeSpan.FromSeconds(30));
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com"),
            logs.CreateLogger(nameof(ResilientExecutor)), maxRetries: 0, TimeSpan.Zero,
            new CircuitBreaker(5, TimeSpan.FromMinutes(1)), throttle);
        var calls = 0;
        var stopwatch = Stopwatch.StartNew();

        using (RpcExecutionPolicy.LimitRetries(0, TimeSpan.FromMilliseconds(100)))
            await Assert.ThrowsAsync<ChainRpcException>(() => executor.Execute(() =>
            {
                calls++;
                return Task.FromResult(27);
            }, CancellationToken.None));

        Assert.Equal(0, calls);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Timed out after {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task DelaysAtLeastOneSecondBeforeRetryingRateLimitedRequests()
    {
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com"),
            logs.CreateLogger(nameof(ResilientExecutor)), 1, TimeSpan.Zero,
            new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var calls = 0;
        var stopwatch = Stopwatch.StartNew();
        var elapsedOnRetry = TimeSpan.Zero;

        var result = await executor.Execute(() =>
        {
            calls++;
            if (calls == 1)
                return Task.FromException<int>(
                    new ChainRpcException("rate limited", 429, transient: true));

            elapsedOnRetry = stopwatch.Elapsed;
            return Task.FromResult(27);
        }, CancellationToken.None);

        Assert.Equal(27, result);
        Assert.Equal(2, calls);
        Assert.True(elapsedOnRetry >= TimeSpan.FromSeconds(1), $"Retry started after {elapsedOnRetry}.");
    }

    [Fact]
    public async Task HonorsRetryAfterWhenItExceedsTheAdaptiveBackoff()
    {
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com"),
            logs.CreateLogger(nameof(ResilientExecutor)), 1, TimeSpan.Zero,
            new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var calls = 0;
        var stopwatch = Stopwatch.StartNew();

        await executor.Execute(() =>
        {
            calls++;
            return calls == 1
                ? Task.FromException<int>(new ChainRpcException(
                    "rate limited", 429, transient: true, retryAfter: TimeSpan.FromMilliseconds(1500)))
                : Task.FromResult(27);
        }, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(1500), $"Retry started after {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task SerializesConcurrentRequestsToTheSameEndpoint()
    {
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com"),
            logs.CreateLogger(nameof(ResilientExecutor)), 0, TimeSpan.Zero,
            new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var activeRequests = 0;
        var maximumActiveRequests = 0;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => executor.Execute(async () =>
        {
            var active = Interlocked.Increment(ref activeRequests);
            int currentMaximum;
            while (active > (currentMaximum = Volatile.Read(ref maximumActiveRequests)) &&
                   Interlocked.CompareExchange(ref maximumActiveRequests, active, currentMaximum) != currentMaximum)
            {
            }
            await Task.Delay(20);
            Interlocked.Decrement(ref activeRequests);
            return 1;
        }, CancellationToken.None)));

        Assert.Equal(1, maximumActiveRequests);
    }

    [Fact]
    public async Task DoesNotRetryPermanentErrorsAndOpensBreakerAfterTransientExhaustion()
    {
        using var logs = new LogCapture();
        var breaker = new CircuitBreaker(1, TimeSpan.FromMinutes(1));
        var executor = new ResilientExecutor(
            new Uri("https://rpc.example.com/path-secret"),
            logs.CreateLogger(nameof(ResilientExecutor)), 3, TimeSpan.Zero, breaker);
        var calls = 0;

        await Assert.ThrowsAsync<ChainRpcException>(() => executor.Execute<int>(() =>
        {
            calls++;
            return Task.FromException<int>(new ChainRpcException("invalid request"));
        }, CancellationToken.None));
        Assert.Equal(1, calls);

        await Assert.ThrowsAsync<ChainRpcException>(() => executor.Execute<int>(() =>
        {
            calls++;
            return Task.FromException<int>(new ChainRpcException("temporary", transient: true));
        }, CancellationToken.None));
        Assert.Equal(5, calls);
        Assert.True(breaker.IsOpen);

        var blocked = await Assert.ThrowsAsync<ChainRpcUnavailableException>(() =>
            executor.Execute(() => Task.FromResult(1), CancellationToken.None));
        Assert.DoesNotContain("/path-secret", blocked.Message);
        Assert.DoesNotContain("/path-secret", string.Join(Environment.NewLine, logs.Entries));
    }

    [Fact]
    public async Task LogsAttemptDetailsAtTraceAndIncludesFailureDetailsAtWarning()
    {
        const string endpointValue = "https://rpc.example.com/secret/path?key=private";
        using var logs = new LogCapture();
        var executor = new ResilientExecutor(
            new Uri(endpointValue), logs.CreateLogger(nameof(ResilientExecutor)),
            maxRetries: 1, TimeSpan.Zero, new CircuitBreaker(5, TimeSpan.FromMinutes(1)));
        var failure = new RpcClientUnknownException(
            "RPC request failed",
            new HttpRequestException($"Connection reset while calling {endpointValue}"));

        await Assert.ThrowsAsync<ChainRpcException>(() =>
            executor.Execute<int>(() => Task.FromException<int>(failure), CancellationToken.None));

        var output = string.Join(Environment.NewLine, logs.Entries);
        Assert.Contains(logs.Levels, level => level == LogLevel.Trace);
        Assert.Contains("attempt 1/2", output);
        Assert.Contains("attempt 2/2", output);
        Assert.Contains("Connection reset", output);
        Assert.Contains(endpointValue, output);
    }
}
