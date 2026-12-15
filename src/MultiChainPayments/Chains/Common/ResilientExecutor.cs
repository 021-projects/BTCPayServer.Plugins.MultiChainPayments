// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Logging;
using Nethereum.JsonRpc.Client;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

public static class RpcExecutionPolicy
{
    // Keep temporary retry overrides isolated to the current async request flow.
    private static readonly AsyncLocal<int?> RetryLimit = new();
    private static readonly AsyncLocal<CancellationToken?> RequestTimeoutToken = new();

    public static IDisposable LimitRetries(int maxRetries, TimeSpan? requestTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (requestTimeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        var previous = RetryLimit.Value;
        var previousTimeoutToken = RequestTimeoutToken.Value;
        var timeoutSource = requestTimeout is { } duration
            ? new CancellationTokenSource(duration)
            : null;
        RetryLimit.Value = maxRetries;
        RequestTimeoutToken.Value = timeoutSource?.Token;
        return new RetryLimitScope(previous, previousTimeoutToken, timeoutSource);
    }

    internal static int? MaxRetriesOverride => RetryLimit.Value;
    internal static CancellationToken? RequestTimeoutTokenOverride => RequestTimeoutToken.Value;

    private sealed class RetryLimitScope(
        int? previous,
        CancellationToken? previousTimeoutToken,
        CancellationTokenSource? timeoutSource) : IDisposable
    {
        public void Dispose()
        {
            RetryLimit.Value = previous;
            RequestTimeoutToken.Value = previousTimeoutToken;
            timeoutSource?.Dispose();
        }
    }
}

public sealed class ResilientExecutor
{
    private readonly Uri endpoint;
    private readonly ILogger logger;
    private readonly int maxRetries;
    private readonly TimeSpan retryBaseDelay;
    private readonly CircuitBreaker breaker;
    private readonly AdaptiveRpcThrottle _throttle;

    public ResilientExecutor(
        Uri endpoint,
        ILogger logger,
        int maxRetries,
        TimeSpan retryBaseDelay,
        CircuitBreaker breaker)
        : this(endpoint, logger, maxRetries, retryBaseDelay, breaker, new AdaptiveRpcThrottle())
    {
    }

    internal ResilientExecutor(
        Uri endpoint,
        ILogger logger,
        int maxRetries,
        TimeSpan retryBaseDelay,
        CircuitBreaker breaker,
        AdaptiveRpcThrottle throttle)
    {
        this.endpoint = endpoint;
        this.logger = logger;
        this.maxRetries = maxRetries;
        this.retryBaseDelay = retryBaseDelay;
        this.breaker = breaker;
        _throttle = throttle;
    }

    private string Host => endpoint.Host;

    public async Task<T> Execute<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        if (!breaker.TryEnter())
            throw new ChainRpcUnavailableException($"RPC endpoint {Host} is temporarily disabled after repeated failures.");

        using var timeoutSource = RpcExecutionPolicy.RequestTimeoutTokenOverride is { } timeoutToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutToken)
            : null;
        var executionCt = timeoutSource?.Token ?? ct;
        var retryLimit = RpcExecutionPolicy.MaxRetriesOverride ?? maxRetries;
        ChainRpcException? last = null;
        for (var attempt = 0; attempt <= retryLimit; attempt++)
        {
            if (attempt > 0 && last?.RateLimited != true)
            {
                var delay = TimeSpan.FromMilliseconds(
                    retryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1) *
                    (0.8 + Random.Shared.NextDouble() * 0.4));
                await Task.Delay(delay, executionCt);
            }

            try
            {
                using var requestLease = await _throttle.EnterAsync(executionCt);
                var result = await operation().WaitAsync(executionCt);
                _throttle.OnSuccess();
                breaker.OnSuccess();
                return result;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var mapped = Map(e);
                var details = e.ToString();
                logger.LogTrace(
                    "RPC {Host} attempt {Attempt}/{Attempts} failed: {Reason}. Exception details: {ExceptionDetails}",
                    Host, attempt + 1, retryLimit + 1, mapped.Message, details);

                if (mapped.RateLimited)
                    _throttle.OnRateLimited(mapped.RetryAfter);

                if (mapped.Transient && attempt < retryLimit && !executionCt.IsCancellationRequested)
                {
                    last = mapped;
                    continue;
                }

                if (mapped.Transient)
                    breaker.OnFailure();
                else
                    breaker.OnSuccess();
                if (mapped.Transient)
                    logger.LogWarning(
                        "RPC {Host} failed after {Attempts} attempts: {Reason}. Exception details: {ExceptionDetails}",
                        Host, attempt + 1, mapped.Message, details);
                throw mapped;
            }
        }

        throw last ?? new ChainRpcException("RPC request failed.", transient: true);
    }

    private ChainRpcException Map(Exception exception)
    {
        switch (exception)
        {
            case ChainRpcException
                {
                    InnerException: RpcResponseException response
                } wrappedException
                when response.RpcError.Code == (int)HttpStatusCode.TooManyRequests ||
                     IsRateLimitError(response.RpcError.Code, response.RpcError.Message):
                return new ChainRpcException(
                    wrappedException.Message,
                    response.RpcError.Code,
                    true,
                    wrappedException,
                    rateLimited: true);
            case ChainRpcException rpcException:
                return rpcException;
            case RpcResponseException response:
                var message = response.RpcError.Message;
                var formattedMessage = message.Length <= 200 ? message + $" (code {response.RpcError.Code})" :
                    message[..200] + $" (code {response.RpcError.Code})";
                if (IsLogRecipientLimitError(message))
                    return new RpcLogRecipientLimitException(formattedMessage, response.RpcError.Code, response);
                if (!IsRateLimitError(response.RpcError.Code, message) && IsLogQueryLimitError(message))
                    return new RpcLogQueryLimitException(formattedMessage, response.RpcError.Code, response);
                if (response.RpcError.Code == (int)HttpStatusCode.TooManyRequests ||
                    IsRateLimitError(response.RpcError.Code, message))
                    return new ChainRpcException(
                        formattedMessage, response.RpcError.Code, true, response, rateLimited: true);
                return new ChainRpcException(formattedMessage, response.RpcError.Code);
            case RpcResponseFormatException:
                return new ChainRpcException("RPC returned an invalid response.");
            case RpcClientTimeoutException:
            case OperationCanceledException:
                return new ChainRpcException($"RPC {Host} timed out.", transient: true);
            case RpcClientUnknownException { InnerException: RpcRateLimitHttpRequestException rateLimit }:
                return new ChainRpcException(
                    $"RPC {Host} returned HTTP 429.",
                    (int)HttpStatusCode.TooManyRequests,
                    true,
                    rateLimit,
                    rateLimit.RetryAfter);
            case RpcClientUnknownException { InnerException: HttpRequestException { StatusCode: { } status } }:
                var code = (int)status;
                if (status == HttpStatusCode.TooManyRequests || code >= 500)
                    return new ChainRpcException($"RPC {Host} returned HTTP {code}.", code, true);
                if (code is >= 300 and < 400)
                    return new ChainRpcException($"RPC {Host} attempted a redirect, which is not allowed.", code);
                return new ChainRpcException($"RPC {Host} returned HTTP {code}.", code);
            case RpcClientUnknownException { InnerException: HttpRequestException request }:
                return new ChainRpcException($"RPC {Host} is unreachable ({request.HttpRequestError}).", transient: true);
            default:
                return new ChainRpcException($"RPC {Host} request failed ({exception.GetType().Name}).", transient: true);
        }
    }

    private static bool IsRateLimitError(string message) =>
        message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("rate-limit", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("request rate", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("request limit", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("request quota", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("throttl", StringComparison.OrdinalIgnoreCase) ||
        message.Equals("limit exceeded", StringComparison.OrdinalIgnoreCase) ||
        message.StartsWith("limit exceeded:", StringComparison.OrdinalIgnoreCase);

    private static bool IsRateLimitError(int code, string message) =>
        IsRateLimitError(message) ||
        (code == -32005 && !IsLogQueryLimitError(message));

    private static bool IsLogRecipientLimitError(string message) =>
        message.Contains("specify less number of address", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("addresses or topics per search position", StringComparison.OrdinalIgnoreCase) ||
        (message.Contains("filters", StringComparison.OrdinalIgnoreCase) &&
         message.Contains("current limit is", StringComparison.OrdinalIgnoreCase));

    private static bool IsLogQueryLimitError(string message)
    {
        var mentionsLimit = message.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("exceed", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("too wide", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("too large", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("more than", StringComparison.OrdinalIgnoreCase);
        var mentionsRange = message.Contains("range", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("block", StringComparison.OrdinalIgnoreCase);
        var mentionsResults = message.Contains("result", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("log", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("response size", StringComparison.OrdinalIgnoreCase);
        return mentionsLimit && (mentionsRange || mentionsResults);
    }
}
