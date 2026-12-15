// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public sealed class ChainRegistry
{
    private readonly IReadOnlyDictionary<ChainKey, ChainDescriptor> _chains;

    private ChainRegistry(IEnumerable<ChainDescriptor> chains)
    {
        _chains = chains.ToDictionary(chain => chain.Key);
        Chains = _chains.Values.ToArray();
    }

    public IReadOnlyCollection<ChainDescriptor> Chains { get; }

    public ChainDescriptor Get(ChainKey key) =>
        _chains.TryGetValue(key, out var chain)
            ? chain
            : throw new KeyNotFoundException($"Chain '{key}' is not enabled.");

    public ChainDescriptor? Find(ChainKey key) =>
        _chains.TryGetValue(key, out var chain) ? chain : null;

    public ChainDescriptor? FindByNetworkId(ulong networkId) =>
        Chains.FirstOrDefault(chain => chain.NetworkId == networkId);

    public static ChainRegistry From(IConfiguration configuration)
    {
        var configured = configuration["BTCPAY_MCPAY_CHAINS"];
        var keys = string.IsNullOrWhiteSpace(configured)
            ? BuiltInChains.All.Select(chain => chain.Key.Value).ToArray()
            : configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (keys.Length == 0)
            throw new InvalidOperationException("BTCPAY_MCPAY_CHAINS must contain at least one supported chain.");

        var chains = new List<ChainDescriptor>();
        foreach (var key in keys)
        {
            var chain = BuiltInChains.All.FirstOrDefault(candidate =>
                string.Equals(candidate.Key.Value, key, StringComparison.OrdinalIgnoreCase));
            if (chain is null)
            {
                var supported = string.Join(", ", BuiltInChains.All.Select(candidate => $"'{candidate.Key}'"));
                throw new InvalidOperationException(
                    $"Chain '{key}' is not implemented. Currently supported chains: {supported}.");
            }

            if (!chains.Any(enabled => enabled.Key == chain.Key))
                chains.Add(WithConfiguredNetworkId(configuration, chain));
        }

        return new ChainRegistry(chains);
    }

    private static ChainDescriptor WithConfiguredNetworkId(
        IConfiguration configuration,
        ChainDescriptor chain)
    {
        var setting = $"BTCPAY_MCPAY_{chain.Key.Value.ToUpperInvariant()}_NETWORK_ID";
        var networkId = configuration[setting]?.Trim();
        if (string.IsNullOrEmpty(networkId))
            return chain;

        if (!ulong.TryParse(networkId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericNetworkId) ||
            numericNetworkId == 0)
            throw new InvalidOperationException($"{setting} must be a positive decimal network ID.");

        return chain with { NetworkId = numericNetworkId };
    }
}
