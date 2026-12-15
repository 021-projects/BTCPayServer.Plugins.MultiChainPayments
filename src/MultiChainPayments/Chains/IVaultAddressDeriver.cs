// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Collections.Generic;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public interface IVaultAddressDeriver
{
    string Predict(VaultDeployment deployment, string wallet, long index);
    IReadOnlyList<string> PredictRange(VaultDeployment deployment, string wallet, long from, int count);
}
