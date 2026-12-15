// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BTCPayServer.Plugins.MultiChainPayments.Migrations;

[DbContext(typeof(MultiChainPaymentsDbContext))]
partial class MultiChainPaymentsDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder b)
    {
        b.HasDefaultSchema("multichainpayments")
            .HasAnnotation("ProductVersion", "10.0.0")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);
        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(b);

        var chainKeyConverter = new ValueConverter<ChainKey, string>(
            key => key.Value,
            value => new ChainKey(value));

        b.Entity<VaultScope>(e =>
        {
            e.ToTable("vault_scope", t => t.HasCheckConstraint("ck_vault_scope_next_index", "next_index >= 0"));
            e.HasKey(x => x.Id);
            e.HasAlternateKey(x => new { x.Id, x.ChainKey }).HasName("AK_vault_scope_id_chain_key");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(e.Property(x => x.Id));
            e.Property(x => x.StoreId).HasColumnName("store_id").HasMaxLength(50).IsRequired();
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter).IsRequired();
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
            e.ToTable("vault", t => t.HasCheckConstraint("ck_vault_idx", "idx >= 0"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(e.Property(x => x.Id));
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
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter).IsRequired();
            e.Property(x => x.RpcUrl).HasColumnName("rpc_url").IsRequired();
            e.Property(x => x.RpcHeaders).HasColumnName("rpc_headers").IsRequired();
            e.Property(x => x.MaxLookback).HasColumnName("max_lookback").IsRequired();
        });

        b.Entity<RpcCheckpoint>(e =>
        {
            e.ToTable("rpc_checkpoint");
            e.HasKey(x => new { x.ChainKey, x.RpcUrl });
            e.Property(x => x.ChainKey).HasColumnName("chain_key").HasMaxLength(32)
                .HasConversion(chainKeyConverter);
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
            NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(e.Property(x => x.Id));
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
            e.ToTable("vault_sweep", t => t.HasCheckConstraint("ck_vault_sweep_status", "status IN (0, 1, 2, 3)"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(e.Property(x => x.Id));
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

    internal void BuildCurrentModel(ModelBuilder modelBuilder) => BuildModel(modelBuilder);
}
