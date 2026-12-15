// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>
/// Server-level settings, read once from BTCPay's configuration (command line, environment as
/// <c>BTCPAY_MCPAY_*</c>, or the settings file). Merchants cannot change them.
/// </summary>
public sealed class MultiChainPaymentsOptions
{
    public bool AllowLoopbackHttp { get; set; }
    public TimeSpan MaxGracePeriod { get; set; } = TimeSpan.FromDays(7);
    public int MaxWatchesPerGroup { get; set; } = 5000;
    public int ClosedWatchRetentionDays { get; set; } = 30;
    public int DormantWatchTtlDays { get; set; } = 90;
    public int MaxDormantWatches { get; set; } = 10_000;
    public int MaxRpcGroups { get; set; } = 32;
    public int MaxRecoveryScan { get; set; } = 10_000;
    public TimeSpan BootstrapLookback { get; set; } = TimeSpan.FromDays(49);

    public static MultiChainPaymentsOptions From(IConfiguration configuration)
    {
        var o = new MultiChainPaymentsOptions();

        string? Get(string name) => configuration[$"BTCPAY_MCPAY_{name}"];

        T Parse<T>(string name, T fallback, Func<string, T?> parse) where T : struct =>
            Get(name) is { Length: > 0 } s && parse(s) is { } v ? v : fallback;

        o.AllowLoopbackHttp = Parse("ALLOW_LOOPBACK_HTTP", false,
            s => bool.TryParse(s, out var v) ? v : null);

        o.MaxGracePeriod = TimeSpan.FromDays(Parse("MAX_GRACE_DAYS", o.MaxGracePeriod.TotalDays,
            s => double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null));

        o.MaxWatchesPerGroup = Parse("MAX_WATCHES", o.MaxWatchesPerGroup,
            s => int.TryParse(s, out var v) && v > 0 ? v : null);

        o.ClosedWatchRetentionDays = Parse("CLOSED_WATCH_RETENTION_DAYS", o.ClosedWatchRetentionDays,
            s => int.TryParse(s, out var v) && v > 0 ? v : null);

        o.DormantWatchTtlDays = Parse("DORMANT_WATCH_TTL_DAYS", o.DormantWatchTtlDays,
            s => int.TryParse(s, out var v) && v > 0 ? v : null);

        o.MaxDormantWatches = Parse("MAX_DORMANT_WATCHES", o.MaxDormantWatches,
            s => int.TryParse(s, out var v) && v > 0 ? v : null);

        o.MaxRpcGroups = Parse("MAX_RPC_GROUPS", o.MaxRpcGroups,
            s => int.TryParse(s, out var v) && v > 0 ? v : null);

        return o;
    }
}
