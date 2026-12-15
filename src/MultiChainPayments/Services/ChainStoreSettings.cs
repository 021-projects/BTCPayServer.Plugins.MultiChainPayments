// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Services.Invoices;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services.Stores;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface IChainStoreSettings
{
    ChainPaymentMethodConfig? GetConfig(StoreData store, ChainDescriptor chain);
    bool IsEnabled(StoreData store, ChainDescriptor chain);

    /// <summary>Cached for a short time; used by the watcher to find each store's RPC endpoint.</summary>
    Task<ChainStoreContext?> GetContext(string storeId, ChainKey chainKey);
    Task<string?> GetRpcHeaders(string storeId, ChainKey chainKey);
    Task SaveEndpoint(ChainStoreContext context, CancellationToken ct = default);
    Task ClearEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default);
    Task<int> GetRequiredConfirmations(string storeId, ChainKey chainKey);
}

public sealed class ChainStoreSettings : IChainStoreSettings, IDisposable
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializer Serializer = BlobSerializer.CreateSerializer().Serializer;
    private sealed record CachedSettings(DateTimeOffset At, int RequiredConfirmations);
    private readonly StoreRepository _stores;
    private readonly IStoreEndpointStore _endpointStore;
    private readonly ChainRegistry _chainRegistry;
    private readonly ChainOptionsRegistry _chainOptions;
    private readonly ChainFamilyRegistry _families;
    private readonly ConcurrentDictionary<string, CachedSettings> _cache = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, ChainStoreContext? Context)> _endpointCache = new();
    private readonly TimeProvider _timeProvider;
    private readonly IEventAggregatorSubscription _storeUpdatedSubscription;
    private readonly IEventAggregatorSubscription _storeRemovedSubscription;

    public ChainStoreSettings(
        StoreRepository stores,
        IStoreEndpointStore endpointStore,
        ChainRegistry chainRegistry,
        ChainOptionsRegistry chainOptions,
        ChainFamilyRegistry families,
        EventAggregator eventAggregator,
        TimeProvider timeProvider)
    {
        _stores = stores;
        _endpointStore = endpointStore;
        _chainRegistry = chainRegistry;
        _chainOptions = chainOptions;
        _families = families;
        _timeProvider = timeProvider;
        _storeUpdatedSubscription = eventAggregator.Subscribe<StoreEvent.Updated>(ev => InvalidateCache(ev.StoreId));
        _storeRemovedSubscription = eventAggregator.Subscribe<StoreEvent.Removed>(ev => InvalidateCache(ev.StoreId));
    }

    public ChainPaymentMethodConfig? GetConfig(StoreData store, ChainDescriptor chain) =>
        store.GetPaymentMethodConfig(ChainPaymentMethodIds.Native(chain))?.ToObject<ChainPaymentMethodConfig>(Serializer);

    public bool IsEnabled(StoreData store, ChainDescriptor chain) =>
        !store.GetStoreBlob().IsExcluded(ChainPaymentMethodIds.Native(chain));

    public async Task<ChainStoreContext?> GetContext(string storeId, ChainKey chainKey)
    {
        var key = $"{storeId}/{chainKey.Value}";
        if (_endpointCache.TryGetValue(key, out var cached) && _timeProvider.GetUtcNow() - cached.At < CacheFor)
            return cached.Context;

        var store = await _stores.FindStore(storeId);
        var chain = _chainRegistry.Get(chainKey);
        var config = store is null ? null : GetConfig(store, chain);
        var matchesChain = config?.NetworkId == chain.NetworkId;
        var endpoint = await _endpointStore.GetEndpoint(storeId, chainKey);
        var rpcUrl = !string.IsNullOrWhiteSpace(config?.RpcUrl)
            ? config.RpcUrl
            : endpoint?.RpcUrl;
        var wallet = config?.Wallet;
        var deployment = _chainOptions.Get(chain).Deployment;
        var addresses = _families.Get(chain).Addresses;
        var factory = deployment.TryValidateFactory(addresses, out _) &&
                      addresses.TryParse(deployment.Factory, out var normalizedFactory, out _)
            ? normalizedFactory
            : null;
        if (!RpcHeaderParser.TryParse(endpoint?.RpcHeaders, out var parsedHeaders, out var headerError))
            throw new InvalidOperationException($"Stored RPC headers for {chainKey} are invalid: {headerError}");

        ChainStoreContext? context = string.IsNullOrWhiteSpace(wallet) ||
                                     string.IsNullOrWhiteSpace(factory) ||
                                     string.IsNullOrWhiteSpace(rpcUrl) ||
                                     !matchesChain
            ? null
            : new ChainStoreContext(
                storeId, chain, wallet, factory, new Uri(rpcUrl), parsedHeaders.Headers, endpoint?.MaxLookback ?? 0);

        _endpointCache[key] = (_timeProvider.GetUtcNow(), context);
        return context;
    }

    public async Task<string?> GetRpcHeaders(string storeId, ChainKey chainKey) =>
        (await _endpointStore.GetEndpoint(storeId, chainKey))?.RpcHeaders;

    public async Task SaveEndpoint(ChainStoreContext context, CancellationToken ct = default)
    {
        var headerText = context.RpcHeaders is null
            ? ""
            : string.Join("\n", context.RpcHeaders.Select(header => $"{header.Key}: {header.Value}"));
        if (!RpcHeaderParser.TryParse(headerText, out var parsedHeaders, out var error))
            throw new InvalidOperationException($"RPC headers are invalid: {error}");

        var endpoint = new StoreEndpoint
        {
            StoreId = context.StoreId,
            ChainKey = context.ChainKey,
            RpcUrl = context.RpcUrl.ToString(),
            RpcHeaders = parsedHeaders.Text,
            MaxLookback = context.MaxLookback
        };
        await _endpointStore.UpsertEndpoint(endpoint, ct);
        InvalidateCache(context.StoreId);
    }

    public async Task ClearEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default)
    {
        await _endpointStore.DeleteEndpoint(storeId, chainKey, ct);
        InvalidateCache(storeId);
    }

    private void InvalidateCache(string storeId)
    {
        foreach (var key in _cache.Keys.Where(key => key.StartsWith(storeId + "/", StringComparison.Ordinal)))
            _cache.TryRemove(key, out _);
        foreach (var key in _endpointCache.Keys.Where(key => key.StartsWith(storeId + "/", StringComparison.Ordinal)))
            _endpointCache.TryRemove(key, out _);
    }

    public void Dispose()
    {
        _storeUpdatedSubscription.Dispose();
        _storeRemovedSubscription.Dispose();
    }

    public async Task<int> GetRequiredConfirmations(string storeId, ChainKey chainKey)
        => (await GetSettings(storeId, chainKey)).RequiredConfirmations;

    private async Task<CachedSettings> GetSettings(string storeId, ChainKey chainKey)
    {
        var cacheKey = $"{storeId}/{chainKey.Value}";
        if (_cache.TryGetValue(cacheKey, out var hit) && _timeProvider.GetUtcNow() - hit.At < CacheFor)
            return hit;
        var store = await _stores.FindStore(storeId);
        var chain = _chainRegistry.Get(chainKey);
        var config = store is null ? null : GetConfig(store, chain);
        var settings = new CachedSettings(
            _timeProvider.GetUtcNow(),
            config?.RequiredConfirmations ?? chain.Timing.DefaultConfirmations);
        _cache[cacheKey] = settings;
        return settings;
    }

}
