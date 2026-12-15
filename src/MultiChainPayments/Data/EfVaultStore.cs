// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public sealed class BootstrapAllocationRow
{
    public string StoreId { get; set; } = "";
    public string InvoiceId { get; set; } = "";
    public string ChainKey { get; set; } = "";
    public string Address { get; set; } = "";
    public string? Asset { get; set; }
}

public sealed class EfVaultStore(IDbContextFactory<MultiChainPaymentsDbContext> factory) : IVaultStore
{
    public async Task<Vault?> GetVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Vaults.AsNoTracking()
            .Include(vault => vault.Scope)
            .FirstOrDefaultAsync(vault =>
                vault.Scope.StoreId == storeId &&
                vault.Scope.ChainKey == chainKey &&
                vault.InvoiceId == invoiceId, ct);
    }

    public async Task<Vault?> GetOrCreateVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        string wallet,
        string expectedFactory,
        Func<long, Vault> createAllocation,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var chain = chainKey.Value;
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var existing = await db.Vaults.AsNoTracking()
                .Include(vault => vault.Scope)
                .FirstOrDefaultAsync(vault =>
                    vault.Scope.StoreId == storeId &&
                    vault.Scope.ChainKey == chainKey &&
                    vault.InvoiceId == invoiceId, ct);
            if (existing is not null)
            {
                await transaction.CommitAsync(ct);
                return existing;
            }

            var scopes = await db.VaultScopes.FromSqlInterpolated($"""
                SELECT * FROM multichainpayments.vault_scope
                WHERE store_id = {storeId} AND chain_key = {chain} AND active
                FOR UPDATE
                """).ToListAsync(ct);
            var scope = scopes.FirstOrDefault();

            if (scope is null || scope.Wallet != wallet || scope.Factory != expectedFactory)
                return null;

            var vault = createAllocation(scope.NextIndex);
            vault.ScopeId = scope.Id;
            vault.Scope = scope;
            List<long> inserted;
            try
            {
                inserted = await db.Database.SqlQuery<long>($"""
                    INSERT INTO multichainpayments.vault
                        (scope_id, invoice_id, idx, address, start_block, created_at)
                    VALUES ({vault.ScopeId}, {vault.InvoiceId}, {vault.Idx}, {vault.Address},
                            {vault.StartBlock}, {vault.CreatedAt.ToUniversalTime()})
                    ON CONFLICT (scope_id, invoice_id) DO NOTHING
                    RETURNING id AS "Value"
                    """).ToListAsync(ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                ThrowAllocationConstraintViolation(e);
                throw;
            }

            if (inserted.Count == 0)
            {
                var raced = await db.Vaults.AsNoTracking()
                    .Include(row => row.Scope)
                    .FirstAsync(row => row.ScopeId == scope.Id && row.InvoiceId == invoiceId, ct);
                await transaction.CommitAsync(ct);
                return raced;
            }

            var updated = await db.Database.ExecuteSqlAsync($"""
                UPDATE multichainpayments.vault_scope SET next_index = next_index + 1
                WHERE id = {scope.Id} AND active
                """, ct);
            if (updated != 1)
                throw new DbUpdateConcurrencyException($"Active vault scope {scope.Id} changed during allocation.");

            vault.Id = inserted[0];
            scope.NextIndex++;
            await transaction.CommitAsync(ct);
            return vault;
        });
    }

    public async Task<IReadOnlyList<BootstrapVault>> GetBootstrapVaults(
        IReadOnlyCollection<string> storeIds,
        IReadOnlyCollection<string> invoiceIds,
        CancellationToken ct = default)
    {
        if (storeIds.Count == 0 || invoiceIds.Count == 0)
            return [];

        await using var db = await factory.CreateDbContextAsync(ct);
        var stores = storeIds.Distinct(StringComparer.Ordinal).ToArray();
        var invoices = invoiceIds.Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.Database.SqlQuery<BootstrapAllocationRow>($"""
            SELECT scope.store_id AS "StoreId",
                   vault.invoice_id AS "InvoiceId",
                   scope.chain_key AS "ChainKey",
                   vault.address AS "Address",
                   asset.asset AS "Asset"
            FROM multichainpayments.vault AS vault
            JOIN multichainpayments.vault_scope AS scope ON scope.id = vault.scope_id
            LEFT JOIN multichainpayments.vault_asset AS asset ON asset.vault_id = vault.id
            WHERE scope.store_id = ANY({stores}) AND vault.invoice_id = ANY({invoices})
            """).ToListAsync(ct);

        return rows.GroupBy(row => (row.StoreId, row.InvoiceId, row.ChainKey, row.Address))
            .Select(group => new BootstrapVault(
                group.Key.StoreId,
                group.Key.InvoiceId,
                new ChainKey(group.Key.ChainKey),
                group.Key.Address,
                group.Where(row => row.Asset is not null)
                    .Select(row => row.Asset!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()))
            .ToList();
    }

    public async Task<VaultScope?> GetScope(string storeId, ChainKey chainKey, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultScopes.AsNoTracking().FirstOrDefaultAsync(
            scope => scope.StoreId == storeId && scope.ChainKey == chainKey && scope.Active, ct);
    }

    public async Task<bool> IsScopeAssignedToAnotherStore(
        string storeId,
        ChainKey chainKey,
        string wallet,
        string factoryAddress,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultScopes.AsNoTracking().AnyAsync(scope =>
            scope.StoreId != storeId &&
            scope.ChainKey == chainKey &&
            scope.Wallet == wallet &&
            scope.Factory == factoryAddress, ct);
    }

    public async Task UpsertScope(VaultScope state, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var assignedElsewhere = await db.VaultScopes.AnyAsync(scope =>
                    scope.StoreId != state.StoreId &&
                    scope.ChainKey == state.ChainKey &&
                    scope.Wallet == state.Wallet &&
                    scope.Factory == state.Factory, ct);
                if (assignedElsewhere)
                    throw new VaultScopeConflictException();

                var active = await db.VaultScopes.FirstOrDefaultAsync(scope =>
                    scope.StoreId == state.StoreId && scope.ChainKey == state.ChainKey && scope.Active, ct);

                if (active is not null &&
                    string.Equals(active.Wallet, state.Wallet, StringComparison.Ordinal) &&
                    string.Equals(active.Factory, state.Factory, StringComparison.Ordinal))
                {
                    active.NextIndex = Math.Max(active.NextIndex, state.NextIndex);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return;
                }

                if (active is not null)
                {
                    active.Active = false;
                    await db.SaveChangesAsync(ct);
                }

                var existing = await db.VaultScopes.FirstOrDefaultAsync(scope =>
                    scope.StoreId == state.StoreId &&
                    scope.ChainKey == state.ChainKey &&
                    scope.Wallet == state.Wallet &&
                    scope.Factory == state.Factory, ct);
                if (existing is null)
                {
                    state.Id = 0;
                    state.Active = true;
                    db.VaultScopes.Add(state);
                }
                else
                {
                    existing.Active = true;
                    existing.NextIndex = Math.Max(existing.NextIndex, state.NextIndex);
                }

                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            });
        }
        catch (Exception ex) when (ex.GetBaseException() is PostgresException postgres &&
                                   postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
                                   postgres.ConstraintName == "ux_vault_scope_chain_factory_wallet")
        {
            throw new VaultScopeConflictException();
        }
    }

    public async Task DeleteStoreData(string storeId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.VaultSweeps.Where(sweep => sweep.Scope.StoreId == storeId).ExecuteDeleteAsync(ct);
            await db.VaultAssets.Where(watch => watch.Vault.Scope.StoreId == storeId).ExecuteDeleteAsync(ct);
            await db.Vaults.Where(vault => vault.Scope.StoreId == storeId).ExecuteDeleteAsync(ct);
            await db.VaultScopes.Where(scope => scope.StoreId == storeId).ExecuteDeleteAsync(ct);
            await db.StoreEndpoints.Where(endpoint => endpoint.StoreId == storeId).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
        });
    }

    public async Task<HashSet<string>> FilterAllocated(
        ChainKey chainKey,
        IReadOnlyCollection<string> addresses,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var list = addresses.ToList();
        var found = await db.Vaults.AsNoTracking()
            .Where(vault => vault.Scope.ChainKey == chainKey && list.Contains(vault.Address))
            .Select(vault => vault.Address)
            .ToListAsync(ct);
        return found.ToHashSet(StringComparer.Ordinal);
    }

    private static void ThrowAllocationConstraintViolation(PostgresException exception)
    {
        if (exception.ConstraintName is "ux_vault_scope_idx" or "ux_vault_scope_address")
            throw new InvalidOperationException("Address index or address was already allocated.", exception);
    }
}
