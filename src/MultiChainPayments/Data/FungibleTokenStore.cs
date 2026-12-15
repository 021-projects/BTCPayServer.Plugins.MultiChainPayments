// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public interface IFungibleTokenStore
{
    Task<IReadOnlyList<FungibleToken>> GetAll();
    Task ReplaceAll(IReadOnlyCollection<FungibleToken> tokens);
}

public sealed class EfFungibleTokenStore(
    IDbContextFactory<MultiChainPaymentsDbContext> factory,
    ILogger<EfFungibleTokenStore> logger) : IFungibleTokenStore
{
    private int _tableExists;

    public async Task<IReadOnlyList<FungibleToken>> GetAll()
    {
        await using var db = await factory.CreateDbContextAsync();
        if (Volatile.Read(ref _tableExists) == 0)
        {
            var tableExists = await db.Database.SqlQuery<bool>(
                    $"SELECT to_regclass('multichainpayments.fungible_token') IS NOT NULL AND to_regclass('multichainpayments.fungible_token_chain_meta') IS NOT NULL AS \"Value\"")
                .SingleAsync();
            if (!tableExists)
            {
                logger.LogWarning(
                    "The fungible-token catalog tables are not available yet; the catalog will be empty until plugin migrations finish.");
                return [];
            }
            Volatile.Write(ref _tableExists, 1);
        }

        return await db.FungibleTokens.AsNoTracking()
            .Include(token => token.ChainMeta)
            .ToListAsync();
    }

    public async Task ReplaceAll(IReadOnlyCollection<FungibleToken> tokens)
    {
        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.FungibleTokens.ExecuteDeleteAsync();
            db.FungibleTokens.AddRange(tokens);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });
    }
}
