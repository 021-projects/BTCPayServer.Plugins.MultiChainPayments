// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

/// <summary>Opens after N consecutive failures and half-opens after a cool-down. Thread-safe.</summary>
public sealed class CircuitBreaker(int failureThreshold, TimeSpan openFor, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private int _failures;
    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;
    private bool _probing;

    public bool IsOpen
    {
        get
        {
            lock (_gate)
                return _failures >= failureThreshold && _time.GetUtcNow() < _openUntil;
        }
    }

    /// <summary>Returns false while open. After the cool-down a single caller is let through as a probe.</summary>
    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_failures < failureThreshold)
                return true;
            if (_time.GetUtcNow() < _openUntil)
                return false;
            if (_probing)
                return false;
            _probing = true;
            return true;
        }
    }

    public void OnSuccess()
    {
        lock (_gate)
        {
            _failures = 0;
            _probing = false;
        }
    }

    public void OnFailure()
    {
        lock (_gate)
        {
            _failures++;
            _probing = false;
            if (_failures >= failureThreshold)
                _openUntil = _time.GetUtcNow() + openFor;
        }
    }
}
