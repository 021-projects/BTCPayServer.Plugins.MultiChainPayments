// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

public sealed class RpcCallCounter : IDisposable
{
    private static readonly AsyncLocal<RpcCallCounter?> Current = new();
    private readonly RpcCallCounter? _previous;
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

    private RpcCallCounter(RpcCallCounter? previous)
    {
        _previous = previous;
        Current.Value = this;
    }

    public static RpcCallCounter BeginCycle() => new(Current.Value);

    public static void Record(string method, int count = 1)
    {
        if (count > 0)
            Current.Value?._calls.AddOrUpdate(method, count, (_, current) => current + count);
    }

    public IReadOnlyDictionary<string, int> Snapshot() =>
        _calls.OrderBy(call => call.Key, StringComparer.Ordinal)
            .ToDictionary(call => call.Key, call => call.Value, StringComparer.Ordinal);

    public void Dispose()
    {
        if (ReferenceEquals(Current.Value, this))
            Current.Value = _previous;
    }
}
