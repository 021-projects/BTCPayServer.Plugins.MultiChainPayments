// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.MultiChainPayments.Migrations;

[DbContext(typeof(MultiChainPaymentsDbContext))]
[Migration("20261211000000_AddStoreEndpointMaxLookback")]
public partial class AddStoreEndpointMaxLookback : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<int>(
            name: "max_lookback",
            schema: "multichainpayments",
            table: "store_endpoint",
            type: "integer",
            nullable: false,
            defaultValue: 0);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(
            name: "max_lookback",
            schema: "multichainpayments",
            table: "store_endpoint");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        new MultiChainPaymentsDbContextModelSnapshot().BuildCurrentModel(modelBuilder);
}
