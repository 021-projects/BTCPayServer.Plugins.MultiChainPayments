// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

internal sealed class AdaptiveRpcThrottle
{
    private static readonly TimeSpan InitialSpacing = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaximumSpacing = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromDays(1);
    private static readonly TimeSpan MaximumFallbackDelay = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _stateGate = new();
    private TimeSpan _requestSpacing = InitialSpacing;
    private DateTimeOffset _nextRequestAt;
    private DateTimeOffset _blockedUntil;
    private int _rateLimitStreak;
    private int _successesSinceRateLimit;

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _requestGate.WaitAsync(ct);
        try
        {
            TimeSpan delay;
            lock (_stateGate)
            {
                var now = DateTimeOffset.UtcNow;
                var readyAt = _nextRequestAt > _blockedUntil ? _nextRequestAt : _blockedUntil;
                delay = readyAt > now ? readyAt - now : TimeSpan.Zero;
            }

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct);

            lock (_stateGate)
                _nextRequestAt = DateTimeOffset.UtcNow + _requestSpacing;

            return new RequestLease(_requestGate);
        }
        catch
        {
            _requestGate.Release();
            throw;
        }
    }

    public void OnSuccess()
    {
        lock (_stateGate)
        {
            if (_rateLimitStreak == 0 || ++_successesSinceRateLimit < 20)
                return;

            _rateLimitStreak = 0;
            _successesSinceRateLimit = 0;
            _requestSpacing = TimeSpan.FromTicks(
                Math.Max(InitialSpacing.Ticks, (long)(_requestSpacing.Ticks * 0.8)));
        }
    }

    public void OnRateLimited(TimeSpan? retryAfter)
    {
        lock (_stateGate)
        {
            _successesSinceRateLimit = 0;
            _rateLimitStreak++;
            var exponent = Math.Min(_rateLimitStreak - 1, 6);
            var fallbackTicks = Math.Min(
                TimeSpan.FromSeconds(Math.Pow(2, exponent)).Ticks,
                MaximumFallbackDelay.Ticks);
            var fallback = TimeSpan.FromTicks(fallbackTicks) +
                           TimeSpan.FromMilliseconds(Random.Shared.Next(100, 301));
            var serverDelay = retryAfter is { } value && value > TimeSpan.Zero
                ? TimeSpan.FromTicks(Math.Min(value.Ticks, MaximumRetryAfter.Ticks))
                : TimeSpan.Zero;
            if (serverDelay > TimeSpan.Zero)
                serverDelay = TimeSpan.FromTicks(Math.Min(
                    serverDelay.Ticks + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 301)).Ticks,
                    MaximumRetryAfter.Ticks));
            var delay = serverDelay > fallback ? serverDelay : fallback;
            var now = DateTimeOffset.UtcNow;

            _blockedUntil = now + delay > _blockedUntil ? now + delay : _blockedUntil;
            var increasedSpacing = TimeSpan.FromTicks(Math.Min(
                Math.Max(_requestSpacing.Ticks * 2, TimeSpan.FromMilliseconds(250).Ticks),
                MaximumSpacing.Ticks));
            _requestSpacing = increasedSpacing;
        }
    }

    private sealed class RequestLease(SemaphoreSlim requestGate) : IDisposable
    {
        private SemaphoreSlim? _requestGate = requestGate;

        public void Dispose() => Interlocked.Exchange(ref _requestGate, null)?.Release();
    }
}

internal sealed class RpcRateLimitHttpRequestException(TimeSpan? retryAfter)
    : HttpRequestException("RPC endpoint rate limited the request.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class RetryAfterResponseHandler(HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = RpcExecutionPolicy.RequestTimeoutTokenOverride is { } timeoutToken
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutToken)
            : null;
        var response = await base.SendAsync(request, timeoutSource?.Token ?? cancellationToken);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return response;

        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response.Headers.RetryAfter?.Date is { } date)
            retryAfter = date - DateTimeOffset.UtcNow;

        response.Dispose();
        throw new RpcRateLimitHttpRequestException(retryAfter);
    }
}
