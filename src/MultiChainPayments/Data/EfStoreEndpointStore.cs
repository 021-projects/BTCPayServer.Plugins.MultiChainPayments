// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public sealed class EfStoreEndpointStore(IDbContextFactory<MultiChainPaymentsDbContext> factory) : IStoreEndpointStore
{
    public async Task<StoreEndpoint?> GetEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.StoreEndpoints.AsNoTracking()
            .FirstOrDefaultAsync(endpoint => endpoint.StoreId == storeId && endpoint.ChainKey == chainKey, ct);
    }

    public async Task UpsertEndpoint(StoreEndpoint endpoint, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var chain = endpoint.ChainKey.Value;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO multichainpayments.store_endpoint (store_id, chain_key, rpc_url, rpc_headers, max_lookback)
            VALUES ({endpoint.StoreId}, {chain}, {endpoint.RpcUrl}, {endpoint.RpcHeaders}, {endpoint.MaxLookback})
            ON CONFLICT (store_id, chain_key) DO UPDATE
                SET rpc_url = EXCLUDED.rpc_url,
                    rpc_headers = EXCLUDED.rpc_headers,
                    max_lookback = EXCLUDED.max_lookback
            """, ct);
    }

    public async Task DeleteEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.StoreEndpoints
            .Where(endpoint => endpoint.StoreId == storeId && endpoint.ChainKey == chainKey)
            .ExecuteDeleteAsync(ct);
    }
}
