// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BTCPayServer.Plugins.MultiChainPayments.Migrations;

[DbContext(typeof(MultiChainPaymentsDbContext))]
[Migration("20261106222800_Initial")]
public partial class Initial : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "multichainpayments");

        migrationBuilder.CreateTable(
            name: "fungible_token",
            schema: "multichainpayments",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                code = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                symbol = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                svg_icon = table.Column<string>(type: "text", nullable: false),
                divisibility = table.Column<int>(type: "integer", nullable: false),
                default_rate_rule = table.Column<string>(type: "text", nullable: true),
                poll_every_block = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_fungible_token", x => x.id));

        migrationBuilder.CreateTable(
            name: "rpc_checkpoint",
            schema: "multichainpayments",
            columns: table => new
            {
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                rpc_url = table.Column<string>(type: "text", nullable: false),
                network_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                last_block = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_rpc_checkpoint", x => new { x.chain_key, x.rpc_url }));

        migrationBuilder.CreateTable(
            name: "rpc_scan_transfer",
            schema: "multichainpayments",
            columns: table => new
            {
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                rpc_url = table.Column<string>(type: "text", nullable: false),
                network_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                transfer_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                block_number = table.Column<long>(type: "bigint", nullable: false),
                address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                asset_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                transaction_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                transfer_index = table.Column<long>(type: "bigint", nullable: true),
                value = table.Column<BigInteger>(type: "numeric(78,0)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey(
                    "PK_rpc_scan_transfer",
                    x => new { x.chain_key, x.rpc_url, x.network_id, x.transfer_key });
            });

        migrationBuilder.CreateTable(
            name: "store_endpoint",
            schema: "multichainpayments",
            columns: table => new
            {
                store_id = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                rpc_url = table.Column<string>(type: "text", nullable: false),
                rpc_headers = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_store_endpoint", x => new { x.store_id, x.chain_key }));

        migrationBuilder.CreateTable(
            name: "vault_scope",
            schema: "multichainpayments",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                store_id = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                wallet = table.Column<string>(type: "character varying(42)", maxLength: 42, nullable: false),
                factory = table.Column<string>(type: "character varying(42)", maxLength: 42, nullable: false),
                next_index = table.Column<long>(type: "bigint", nullable: false),
                active = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_vault_scope", x => x.id);
                table.UniqueConstraint("AK_vault_scope_id_chain_key", x => new { x.id, x.chain_key });
                table.CheckConstraint("ck_vault_scope_next_index", "next_index >= 0");
            });

        migrationBuilder.CreateTable(
            name: "fungible_token_chain_meta",
            schema: "multichainpayments",
            columns: table => new
            {
                fungible_token_id = table.Column<long>(type: "bigint", nullable: false),
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                smart_contract_address = table.Column<string>(type: "character varying(42)", maxLength: 42, nullable: false),
                divisibility = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_fungible_token_chain_meta", x => new { x.fungible_token_id, x.chain_key });
                table.ForeignKey(
                    name: "FK_fungible_token_chain_meta_fungible_token_fungible_token_id",
                    column: x => x.fungible_token_id,
                    principalSchema: "multichainpayments",
                    principalTable: "fungible_token",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "vault",
            schema: "multichainpayments",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                scope_id = table.Column<long>(type: "bigint", nullable: false),
                idx = table.Column<long>(type: "bigint", nullable: false),
                address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                invoice_id = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                start_block = table.Column<long>(type: "bigint", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_vault", x => x.id);
                table.CheckConstraint("ck_vault_idx", "idx >= 0");
                table.ForeignKey(
                    name: "FK_vault_vault_scope_scope_id",
                    column: x => x.scope_id,
                    principalSchema: "multichainpayments",
                    principalTable: "vault_scope",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "vault_sweep",
            schema: "multichainpayments",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                scope_id = table.Column<long>(type: "bigint", nullable: false),
                chain_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                tx_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                sender = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                status = table.Column<short>(type: "smallint", nullable: false),
                block_number = table.Column<long>(type: "bigint", nullable: true),
                block_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_by = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_vault_sweep", x => x.id);
                table.CheckConstraint("ck_vault_sweep_status", "status IN (0, 1, 2, 3)");
                table.ForeignKey(
                    name: "FK_vault_sweep_vault_scope_scope_id_chain_key",
                    columns: x => new { x.scope_id, x.chain_key },
                    principalSchema: "multichainpayments",
                    principalTable: "vault_scope",
                    principalColumns: new[] { "id", "chain_key" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "vault_asset",
            schema: "multichainpayments",
            columns: table => new
            {
                vault_id = table.Column<long>(type: "bigint", nullable: false),
                asset = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                observed_balance = table.Column<BigInteger>(type: "numeric(78,0)", nullable: false),
                balance_block = table.Column<long>(type: "bigint", nullable: false),
                payment_count = table.Column<int>(type: "integer", nullable: false),
                tier = table.Column<short>(type: "smallint", nullable: false),
                next_lifecycle_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                close_reason = table.Column<short>(type: "smallint", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_vault_asset", x => new { x.vault_id, x.asset });
                table.CheckConstraint("ck_vault_asset_observed_balance", "observed_balance >= 0");
                table.CheckConstraint("ck_vault_asset_payment_count", "payment_count >= 0");
                table.CheckConstraint("ck_vault_asset_tier", "tier IN (0, 1, 2, 3)");
                table.CheckConstraint("ck_vault_asset_close_reason", "close_reason IS NULL OR close_reason IN (0, 1, 2, 3, 4)");
                table.ForeignKey(
                    name: "FK_vault_asset_vault_vault_id",
                    column: x => x.vault_id,
                    principalSchema: "multichainpayments",
                    principalTable: "vault",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "vault_sweep_item",
            schema: "multichainpayments",
            columns: table => new
            {
                sweep_id = table.Column<long>(type: "bigint", nullable: false),
                vault_id = table.Column<long>(type: "bigint", nullable: false),
                asset = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                expected_amount = table.Column<BigInteger>(type: "numeric(78,0)", nullable: false),
                swept_amount = table.Column<BigInteger>(type: "numeric(78,0)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_vault_sweep_item", x => new { x.sweep_id, x.vault_id, x.asset });
                table.CheckConstraint("ck_vault_sweep_item_expected_amount", "expected_amount >= 0");
                table.CheckConstraint("ck_vault_sweep_item_swept_amount", "swept_amount IS NULL OR swept_amount >= 0");
                table.ForeignKey(
                    name: "FK_vault_sweep_item_vault_sweep_sweep_id",
                    column: x => x.sweep_id,
                    principalSchema: "multichainpayments",
                    principalTable: "vault_sweep",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_vault_sweep_item_vault_vault_id",
                    column: x => x.vault_id,
                    principalSchema: "multichainpayments",
                    principalTable: "vault",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ux_fungible_token_chain_meta_chain_contract",
            schema: "multichainpayments",
            table: "fungible_token_chain_meta",
            columns: new[] { "chain_key", "smart_contract_address" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ux_vault_scope_chain_factory_wallet",
            schema: "multichainpayments",
            table: "vault_scope",
            columns: new[] { "chain_key", "factory", "wallet" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ux_vault_scope_active_store_chain",
            schema: "multichainpayments",
            table: "vault_scope",
            columns: new[] { "store_id", "chain_key" },
            unique: true,
            filter: "active");
        migrationBuilder.CreateIndex(
            name: "ux_vault_scope_idx",
            schema: "multichainpayments",
            table: "vault",
            columns: new[] { "scope_id", "idx" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ux_vault_scope_address",
            schema: "multichainpayments",
            table: "vault",
            columns: new[] { "scope_id", "address" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ux_vault_scope_invoice",
            schema: "multichainpayments",
            table: "vault",
            columns: new[] { "scope_id", "invoice_id" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ix_vault_asset_expires_at",
            schema: "multichainpayments",
            table: "vault_asset",
            column: "expires_at",
            filter: "tier IN (0, 1)");
        migrationBuilder.CreateIndex(
            name: "ix_vault_asset_next_lifecycle_check_at",
            schema: "multichainpayments",
            table: "vault_asset",
            column: "next_lifecycle_check_at",
            filter: "tier IN (0, 1)");
        migrationBuilder.CreateIndex(
            name: "ix_vault_asset_unswept_observed_balance",
            schema: "multichainpayments",
            table: "vault_asset",
            column: "vault_id",
            filter: "observed_balance > 0");
        migrationBuilder.CreateIndex(
            name: "ix_vault_asset_closed_at",
            schema: "multichainpayments",
            table: "vault_asset",
            column: "closed_at",
            filter: "tier = 3");
        migrationBuilder.CreateIndex(
            name: "ux_vault_sweep_chain_tx_hash",
            schema: "multichainpayments",
            table: "vault_sweep",
            columns: new[] { "chain_key", "tx_hash" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "ix_vault_sweep_scope_chain",
            schema: "multichainpayments",
            table: "vault_sweep",
            columns: new[] { "scope_id", "chain_key" });
        migrationBuilder.CreateIndex(
            name: "ix_vault_sweep_item_vault_id",
            schema: "multichainpayments",
            table: "vault_sweep_item",
            column: "vault_id");
    }
}
