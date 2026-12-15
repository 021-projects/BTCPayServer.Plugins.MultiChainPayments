// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.ComponentModel.DataAnnotations;
using BTCPayServer.Plugins.MultiChainPayments.Services;

namespace BTCPayServer.Plugins.MultiChainPayments.Controllers;

public sealed class ChainSettingsViewModel
{
    public string ChainKey { get; set; } = "";
    public string ChainName { get; set; } = "";
    public bool Enabled { get; set; }

    [Display(Name = "Your wallet")]
    public string? Wallet { get; set; }

    [Display(Name = "RPC provider URL")]
    public string? RpcUrl { get; set; }

    public string? RpcHeaders { get; set; }

    [Range(0, int.MaxValue)]
    [Display(Name = "Maximum lookback (blocks)")]
    public int MaxLookback { get; set; }

    [Range(0, int.MaxValue)]
    [Display(Name = "Required confirmations")]
    public int RequiredConfirmations { get; set; }

    public string? SavedWallet { get; set; }
    public string? Factory { get; set; }
    public ulong NetworkId { get; set; }
    public long NextIndex { get; set; }
    public IndexRecoveryStatus? RecoveryStatus { get; set; }
    // MCPL-AD-COMPONENT-BEGIN
    public NetworkSponsorsPartialViewModel? NetworkSponsors { get; set; }
    // MCPL-AD-COMPONENT-END
}
