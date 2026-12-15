// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using Microsoft.EntityFrameworkCore;

#nullable disable

namespace BTCPayServer.Plugins.MultiChainPayments.Migrations;

public partial class Initial
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        new MultiChainPaymentsDbContextModelSnapshot().BuildCurrentModel(modelBuilder);
}
