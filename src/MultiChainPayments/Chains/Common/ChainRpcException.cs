// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

public class ChainRpcException(
    string message,
    int? code = null,
    bool transient = false,
    Exception? inner = null,
    TimeSpan? retryAfter = null,
    bool rateLimited = false)
    : Exception(message, inner)
{
    public int? Code { get; } = code;
    public bool Transient { get; } = transient;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool RateLimited { get; } = rateLimited || code == 429;
}

public class RpcLogQueryLimitException(string message, int? code = null, Exception? inner = null)
    : ChainRpcException(message, code, inner: inner);

public sealed class RpcLogRecipientLimitException(string message, int? code = null, Exception? inner = null)
    : ChainRpcException(message, code, inner: inner);

public sealed class ChainRpcUnavailableException(string message) : ChainRpcException(message, null, true);
