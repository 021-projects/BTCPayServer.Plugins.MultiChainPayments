// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Numerics;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.MultiChainPayments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public enum VaultAssetTier : short
{
    Active = 0,
    Grace = 1,
    Dormant = 2,
    Closed = 3
}

public enum CloseReason : short
{
    Settled = 0,
    ExpiredUnpaid = 1,
    ExpiredPartiallyPaid = 2,
    InvoiceInvalid = 3,
    AssetRemoved = 4
}

public enum VaultSweepStatus : short
{
    Submitted = 0,
    Confirmed = 1,
    Failed = 2,
    Dropped = 3
}

public class VaultScope
{
    public long Id { get; set; }
    public string StoreId { get; set; } = "";
    public ChainKey ChainKey { get; set; }
    public string Wallet { get; set; } = "";
    public string Factory { get; set; } = "";
    public long NextIndex { get; set; }
    public bool Active { get; set; }

    [NotMapped]
    public DateTimeOffset UpdatedAt { get; set; }
}

public class Vault
{
    private string _storeId = "";
    private ChainKey _chainKey;
    private string _wallet = "";
    private string _factory = "";

    public long Id { get; set; }
    public long ScopeId { get; set; }
    public string? InvoiceId { get; set; }
    public long Idx { get; set; }
    public string Address { get; set; } = "";
    public long StartBlock { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public VaultScope Scope { get; set; } = null!;

    [NotMapped]
    public string StoreId { get => Scope?.StoreId ?? _storeId; set => _storeId = value; }
    [NotMapped]
    public ChainKey ChainKey { get => Scope?.ChainKey ?? _chainKey; set => _chainKey = value; }
    [NotMapped]
    public string Wallet { get => Scope?.Wallet ?? _wallet; set => _wallet = value; }
    [NotMapped]
    public string Factory { get => Scope?.Factory ?? _factory; set => _factory = value; }
}

public class VaultAsset
{
    private string _storeId = "";
    private string _invoiceId = "";
    private ChainKey _chainKey;
    private string _address = "";

    [NotMapped]
    public long Id { get; set; }
    public long VaultId { get; set; }
    public string Asset { get; set; } = "";
    public BigInteger LastObservedBalance { get; set; }
    public long BalanceBlock { get; set; }
    public int PaymentCount { get; set; }
    public VaultAssetTier Tier { get; set; }
    public DateTimeOffset? NextLifecycleCheckAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public CloseReason? CloseReason { get; set; }
    public Vault Vault { get; set; } = null!;

    [NotMapped]
    public string StoreId { get => Vault?.Scope?.StoreId ?? _storeId; set => _storeId = value; }
    [NotMapped]
    public string InvoiceId { get => Vault?.InvoiceId ?? _invoiceId; set => _invoiceId = value; }
    [NotMapped]
    public ChainKey ChainKey { get => Vault?.Scope?.ChainKey ?? _chainKey; set => _chainKey = value; }
    [NotMapped]
    public string Address { get => Vault?.Address ?? _address; set => _address = value; }
    [NotMapped]
    public long StartBlock => Vault?.StartBlock ?? 0;
}

public class StoreEndpoint
{
    public string StoreId { get; set; } = "";
    public ChainKey ChainKey { get; set; }
    public string RpcUrl { get; set; } = "";
    public string RpcHeaders { get; set; } = "";
    public int MaxLookback { get; set; }
}

public class RpcCheckpoint
{
    public ChainKey ChainKey { get; set; }
    public string RpcUrl { get; set; } = "";
    public string NetworkId { get; set; } = "";
    public long LastBlock { get; set; }
}

public class RpcScanTransfer
{
    public ChainKey ChainKey { get; set; }
    public string RpcUrl { get; set; } = "";
    public string NetworkId { get; set; } = "";
    public string TransferKey { get; set; } = "";
    public long BlockNumber { get; set; }
    public string Address { get; set; } = "";
    public string AssetKey { get; set; } = "";
    public string? TransactionHash { get; set; }
    public long? TransferIndex { get; set; }
    public BigInteger? Value { get; set; }
}

public class FungibleToken : IFungibleTokenFields
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string SvgIcon { get; set; } = "";
    public int Divisibility { get; set; }
    public string? DefaultRateRule { get; set; }
    public bool PollEveryBlock { get; set; }
    public List<FungibleTokenChainMeta> ChainMeta { get; set; } = [];
}

public class FungibleTokenChainMeta
{
    public long FungibleTokenId { get; set; }
    public FungibleToken FungibleToken { get; set; } = null!;
    public ChainKey ChainKey { get; set; }
    public string SmartContractAddress { get; set; } = "";
    public int Divisibility { get; set; }
}

public class VaultSweep
{
    public long Id { get; set; }
    public long ScopeId { get; set; }
    public ChainKey ChainKey { get; set; }
    public string TxHash { get; set; } = "";
    public string Sender { get; set; } = "";
    public VaultSweepStatus Status { get; set; }
    public long? BlockNumber { get; set; }
    public string? BlockHash { get; set; }
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public VaultScope Scope { get; set; } = null!;
    public List<VaultSweepItem> Items { get; set; } = [];
}

public class VaultSweepItem
{
    public long SweepId { get; set; }
    public long VaultId { get; set; }
    public string Asset { get; set; } = "";
    public BigInteger ExpectedAmount { get; set; }
    public BigInteger? SweptAmount { get; set; }
    public VaultSweep Sweep { get; set; } = null!;
    public Vault Vault { get; set; } = null!;
}

[PluginDatabase("MultiChainPayments_Migrations")]
public class MultiChainPaymentsDbContext(DbContextOptions<MultiChainPaymentsDbContext> options) : BasePluginDbContext<MultiChainPaymentsDbContext>(options)
{
    public const string Schema = "multichainpayments";

    public MultiChainPaymentsDbContext() : this(new DbContextOptions<MultiChainPaymentsDbContext>())
    {
    }

    public DbSet<VaultScope> VaultScopes => Set<VaultScope>();
    public DbSet<Vault> Vaults => Set<Vault>();
    public DbSet<VaultAsset> VaultAssets => Set<VaultAsset>();
    public DbSet<StoreEndpoint> StoreEndpoints => Set<StoreEndpoint>();
    public DbSet<RpcCheckpoint> RpcCheckpoints => Set<RpcCheckpoint>();
    public DbSet<RpcScanTransfer> RpcScanTransfers => Set<RpcScanTransfer>();
    public DbSet<FungibleToken> FungibleTokens => Set<FungibleToken>();
    public DbSet<FungibleTokenChainMeta> FungibleTokenChainMeta => Set<FungibleTokenChainMeta>();
    public DbSet<VaultSweep> VaultSweeps => Set<VaultSweep>();
    public DbSet<VaultSweepItem> VaultSweepItems => Set<VaultSweepItem>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.HasDefaultSchema(Schema);
        var chainKeyConverter = new ValueConverter<ChainKey, string>(
            key => key.Value,
            value => new ChainKey(value));

        b.Entity<VaultScope>(e =>
        {
            e.ToTable("vault_scope", t =>
                t.HasCheckConstraint("ck_vault_scope_next_index", "next_index >= 0"));
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.Id, x.ChainKey }).HasName("AK_vault_scope_id_chain_key");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.StoreId).HasColumnName("store_id").HasMaxLength(50).IsRequired();
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32).HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.Wallet).HasColumnName("wallet").HasMaxLength(42).IsRequired();
            e.Property(x => x.Factory).HasColumnName("factory").HasMaxLength(42).IsRequired();
            e.Property(x => x.NextIndex).HasColumnName("next_index");
            e.Property(x => x.Active).HasColumnName("active");
            e.HasIndex(x => new { x.ChainKey, x.Factory, x.Wallet }).IsUnique()
                .HasDatabaseName("ux_vault_scope_chain_factory_wallet");
            e.HasIndex(x => new { x.StoreId, x.ChainKey }).IsUnique().HasFilter("active")
                .HasDatabaseName("ux_vault_scope_active_store_chain");
        });

        b.Entity<Vault>(e =>
        {
            e.ToTable("vault", t =>
                t.HasCheckConstraint("ck_vault_idx", "idx >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.ScopeId).HasColumnName("scope_id");
            e.Property(x => x.InvoiceId).HasColumnName("invoice_id").HasMaxLength(50);
            e.Property(x => x.Idx).HasColumnName("idx");
            e.Property(x => x.Address).HasColumnName("address").HasMaxLength(64).IsRequired();
            e.Property(x => x.StartBlock).HasColumnName("start_block");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
            e.HasOne(x => x.Scope).WithMany().HasForeignKey(x => x.ScopeId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ScopeId, x.Idx }).IsUnique().HasDatabaseName("ux_vault_scope_idx");
            e.HasIndex(x => new { x.ScopeId, x.Address }).IsUnique().HasDatabaseName("ux_vault_scope_address");
            e.HasIndex(x => new { x.ScopeId, x.InvoiceId }).IsUnique().HasDatabaseName("ux_vault_scope_invoice");
        });

        b.Entity<VaultAsset>(e =>
        {
            e.ToTable("vault_asset", t =>
            {
                t.HasCheckConstraint("ck_vault_asset_observed_balance", "observed_balance >= 0");
                t.HasCheckConstraint("ck_vault_asset_payment_count", "payment_count >= 0");
                t.HasCheckConstraint("ck_vault_asset_tier", "tier IN (0, 1, 2, 3)");
                t.HasCheckConstraint("ck_vault_asset_close_reason", "close_reason IS NULL OR close_reason IN (0, 1, 2, 3, 4)");
            });
            e.HasKey(x => new { x.VaultId, x.Asset });
            e.Property(x => x.VaultId).HasColumnName("vault_id");
            e.Property(x => x.Asset).HasColumnName("asset").HasMaxLength(64).IsRequired();
            e.Property(x => x.LastObservedBalance).HasColumnName("observed_balance").HasColumnType("numeric(78,0)");
            e.Property(x => x.BalanceBlock).HasColumnName("balance_block");
            e.Property(x => x.PaymentCount).HasColumnName("payment_count");
            e.Property(x => x.Tier).HasColumnName("tier").HasColumnType("smallint");
            e.Property(x => x.NextLifecycleCheckAt).HasColumnName("next_lifecycle_check_at").HasColumnType("timestamp with time zone");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamp with time zone");
            e.Property(x => x.ClosedAt).HasColumnName("closed_at").HasColumnType("timestamp with time zone");
            e.Property(x => x.CloseReason).HasColumnName("close_reason").HasColumnType("smallint");
            e.HasOne(x => x.Vault).WithMany().HasForeignKey(x => x.VaultId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.ExpiresAt).HasFilter("tier IN (0, 1)")
                .HasDatabaseName("ix_vault_asset_expires_at");
            e.HasIndex(x => x.NextLifecycleCheckAt).HasFilter("tier IN (0, 1)")
                .HasDatabaseName("ix_vault_asset_next_lifecycle_check_at");
            e.HasIndex(x => x.VaultId).HasFilter("observed_balance > 0")
                .HasDatabaseName("ix_vault_asset_unswept_observed_balance");
            e.HasIndex(x => x.ClosedAt).HasFilter("tier = 3")
                .HasDatabaseName("ix_vault_asset_closed_at");
        });

        b.Entity<StoreEndpoint>(e =>
        {
            e.ToTable("store_endpoint");
            e.HasKey(x => new { x.StoreId, x.ChainKey });
            e.Property(x => x.StoreId).HasColumnName("store_id").HasMaxLength(50).IsRequired();
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32).HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.RpcUrl).HasColumnName("rpc_url").IsRequired();
            e.Property(x => x.RpcHeaders).HasColumnName("rpc_headers").IsRequired();
            e.Property(x => x.MaxLookback).HasColumnName("max_lookback").IsRequired();
        });

        b.Entity<RpcCheckpoint>(e =>
        {
            e.ToTable("rpc_checkpoint");
            e.HasKey(x => new { x.ChainKey, x.RpcUrl });
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.RpcUrl).HasColumnName("rpc_url").IsRequired();
            e.Property(x => x.NetworkId).HasColumnName("network_id").HasMaxLength(64).IsRequired();
            e.Property(x => x.LastBlock).HasColumnName("last_block");
        });

        b.Entity<RpcScanTransfer>(e =>
        {
            e.ToTable("rpc_scan_transfer");
            e.HasKey(x => new { x.ChainKey, x.RpcUrl, x.NetworkId, x.TransferKey });
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.RpcUrl).HasColumnName("rpc_url").IsRequired();
            e.Property(x => x.NetworkId).HasColumnName("network_id").HasMaxLength(64).IsRequired();
            e.Property(x => x.TransferKey).HasColumnName("transfer_key").HasMaxLength(64).IsRequired();
            e.Property(x => x.BlockNumber).HasColumnName("block_number");
            e.Property(x => x.Address).HasColumnName("address").HasMaxLength(64).IsRequired();
            e.Property(x => x.AssetKey).HasColumnName("asset_key").HasMaxLength(64).IsRequired();
            e.Property(x => x.TransactionHash).HasColumnName("transaction_hash").HasMaxLength(128);
            e.Property(x => x.TransferIndex).HasColumnName("transfer_index");
            e.Property(x => x.Value).HasColumnName("value").HasColumnType("numeric(78,0)");
        });

        b.Entity<FungibleToken>(e =>
        {
            e.ToTable("fungible_token");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(64).IsRequired();
            e.Property(x => x.Code).HasColumnName("code").HasMaxLength(12).IsRequired();
            e.Property(x => x.Symbol).HasColumnName("symbol").HasMaxLength(16).IsRequired();
            e.Property(x => x.SvgIcon).HasColumnName("svg_icon").IsRequired();
            e.Property(x => x.Divisibility).HasColumnName("divisibility");
            e.Property(x => x.DefaultRateRule).HasColumnName("default_rate_rule");
            e.Property(x => x.PollEveryBlock).HasColumnName("poll_every_block");
            e.HasMany(x => x.ChainMeta).WithOne(x => x.FungibleToken)
                .HasForeignKey(x => x.FungibleTokenId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<FungibleTokenChainMeta>(e =>
        {
            e.ToTable("fungible_token_chain_meta");
            e.HasKey(x => new { x.FungibleTokenId, x.ChainKey });
            e.Property(x => x.FungibleTokenId).HasColumnName("fungible_token_id");
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter);
            e.Property(x => x.SmartContractAddress).HasColumnName("smart_contract_address")
                .HasMaxLength(42).IsRequired();
            e.Property(x => x.Divisibility).HasColumnName("divisibility");
            e.HasIndex(x => new { x.ChainKey, x.SmartContractAddress }).IsUnique()
                .HasDatabaseName("ux_fungible_token_chain_meta_chain_contract");
        });

        b.Entity<VaultSweep>(e =>
        {
            e.ToTable("vault_sweep", t =>
                t.HasCheckConstraint("ck_vault_sweep_status", "status IN (0, 1, 2, 3)"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.ScopeId).HasColumnName("scope_id");
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.TxHash).HasColumnName("tx_hash").HasMaxLength(128).IsRequired();
            e.Property(x => x.Sender).HasColumnName("sender").HasMaxLength(64).IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasColumnType("smallint");
            e.Property(x => x.BlockNumber).HasColumnName("block_number");
            e.Property(x => x.BlockHash).HasColumnName("block_hash").HasMaxLength(128);
            e.Property(x => x.SubmittedAt).HasColumnName("submitted_at").HasColumnType("timestamp with time zone");
            e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at").HasColumnType("timestamp with time zone");
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50).IsRequired();
            e.HasOne(x => x.Scope).WithMany().HasForeignKey(x => new { x.ScopeId, x.ChainKey })
                .HasPrincipalKey(x => new { x.Id, x.ChainKey }).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ScopeId, x.ChainKey }).HasDatabaseName("ix_vault_sweep_scope_chain");
            e.HasIndex(x => new { x.ChainKey, x.TxHash }).IsUnique().HasDatabaseName("ux_vault_sweep_chain_tx_hash");
        });

        b.Entity<VaultSweepItem>(e =>
        {
            e.ToTable("vault_sweep_item", t =>
            {
                t.HasCheckConstraint("ck_vault_sweep_item_expected_amount", "expected_amount >= 0");
                t.HasCheckConstraint("ck_vault_sweep_item_swept_amount", "swept_amount IS NULL OR swept_amount >= 0");
            });
            e.HasKey(x => new { x.SweepId, x.VaultId, x.Asset });
            e.Property(x => x.SweepId).HasColumnName("sweep_id");
            e.Property(x => x.VaultId).HasColumnName("vault_id");
            e.Property(x => x.Asset).HasColumnName("asset").HasMaxLength(64).IsRequired();
            e.Property(x => x.ExpectedAmount).HasColumnName("expected_amount").HasColumnType("numeric(78,0)");
            e.Property(x => x.SweptAmount).HasColumnName("swept_amount").HasColumnType("numeric(78,0)");
            e.HasOne(x => x.Sweep).WithMany(x => x.Items).HasForeignKey(x => x.SweepId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Vault).WithMany().HasForeignKey(x => x.VaultId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.VaultId).HasDatabaseName("ix_vault_sweep_item_vault_id");
        });
    }
}
