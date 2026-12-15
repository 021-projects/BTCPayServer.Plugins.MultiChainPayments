// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

internal sealed class IdleCache<TKey, TValue> : IDisposable where TKey : notnull
{
    internal sealed class Entry(TValue value, TimeProvider timeProvider, Action<TValue> dispose)
    {
        private readonly object _gate = new();
        private long _lastAccessTicks = timeProvider.GetUtcNow().UtcDateTime.Ticks;
        private int _references = 1;
        private bool _disposed;

        public TValue Value { get; } = value;

        public void Touch() =>
            System.Threading.Interlocked.Exchange(ref _lastAccessTicks, timeProvider.GetUtcNow().UtcDateTime.Ticks);

        public bool IsIdle(DateTime utcNow, TimeSpan timeout) =>
            utcNow.Ticks - System.Threading.Interlocked.Read(ref _lastAccessTicks) >= timeout.Ticks;

        public Lease Acquire()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _references++;
            }

            return new Lease(this);
        }

        public void Release()
        {
            var disposeValue = false;
            lock (_gate)
            {
                _references--;
                if (_references == 0 && !_disposed)
                {
                    _disposed = true;
                    disposeValue = true;
                }
            }

            if (disposeValue)
                dispose(Value);
        }

        internal sealed class Lease : IDisposable
        {
            private Entry? _entry;

            internal Lease(Entry entry) => _entry = entry;

            public TValue Value =>
                _entry is { } entry
                    ? entry.Value
                    : throw new ObjectDisposedException(nameof(Lease));

            public Lease Clone() =>
                (_entry ?? throw new ObjectDisposedException(nameof(Lease))).Acquire();

            public void Dispose()
            {
                var entry = System.Threading.Interlocked.Exchange(ref _entry, null);
                if (entry is null)
                    return;
                entry.Release();
                GC.SuppressFinalize(this);
            }

            ~Lease() => Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleTimeout;
    private readonly int? _maxEntries;
    private readonly Func<Exception>? _capacityError;
    private readonly Action<TValue> _disposeValue;
    private readonly System.Threading.Timer _evictionTimer;
    private bool _disposed;

    public IdleCache(
        TimeProvider timeProvider,
        TimeSpan idleTimeout,
        Action<TValue>? disposeValue = null,
        int? maxEntries = null,
        Func<Exception>? capacityError = null)
    {
        _timeProvider = timeProvider;
        _idleTimeout = idleTimeout;
        _disposeValue = disposeValue ?? (value =>
        {
            if (value is IDisposable disposable)
                disposable.Dispose();
        });
        _maxEntries = maxEntries;
        _capacityError = capacityError;
        _evictionTimer = new System.Threading.Timer(EvictIdle, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public Entry.Lease GetOrCreate(TKey key, Func<TKey, TValue> create)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EvictIdle(_timeProvider.GetUtcNow().UtcDateTime);
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Touch();
                return existing.Acquire();
            }

            if (_maxEntries is { } max && _entries.Count >= Math.Max(1, max))
                throw _capacityError?.Invoke() ?? new InvalidOperationException("The cache capacity has been reached.");

            var entry = new Entry(create(key), _timeProvider, _disposeValue);
            _entries.Add(key, entry);
            return entry.Acquire();
        }
    }

    private void EvictIdle(object? _) => EvictIdle(_timeProvider.GetUtcNow().UtcDateTime);

    private void EvictIdle(DateTime utcNow)
    {
        lock (_gate)
        {
            foreach (var (key, entry) in _entries.ToArray())
                if (entry.IsIdle(utcNow, _idleTimeout))
                {
                    _entries.Remove(key);
                    entry.Release();
                }
        }
    }

    public void Dispose()
    {
        _evictionTimer.Dispose();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var entry in _entries.Values)
                entry.Release();
            _entries.Clear();
        }
    }
}
