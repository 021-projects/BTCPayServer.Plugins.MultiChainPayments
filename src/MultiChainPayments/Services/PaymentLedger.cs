// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed record PaymentLedgerState(BigInteger Balance);
public sealed record PaymentEvidence(string TransactionHash, BigInteger Amount, long? TransferIndex = null);
public sealed record LedgerPayment(
    BigInteger Amount,
    BigInteger PreviousBalance,
    BigInteger BalanceAfter,
    string? TransactionHash,
    bool Unattributed);
public sealed record PaymentLedgerEffects(
    BigInteger Balance,
    IReadOnlyList<LedgerPayment> Payments,
    BigInteger UnattributedResidual,
    bool EvidenceExceedsBalanceDelta);

public static class PaymentLedger
{
    public static PaymentLedgerEffects Apply(
        PaymentLedgerState state,
        BigInteger observedBalance,
        IReadOnlyList<PaymentEvidence> evidence)
    {
        if (observedBalance <= state.Balance)
            return new PaymentLedgerEffects(observedBalance, [], BigInteger.Zero, false);

        var delta = observedBalance - state.Balance;
        var orderedEvidence = evidence
            .Where(item => !string.IsNullOrWhiteSpace(item.TransactionHash) && item.Amount > BigInteger.Zero)
            .GroupBy(item => item.TransactionHash, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PaymentEvidence(
                group.First().TransactionHash,
                group.Aggregate(BigInteger.Zero, (sum, item) => sum + item.Amount),
                group.Min(item => item.TransferIndex)))
            .OrderBy(item => item.TransferIndex ?? long.MaxValue)
            .ThenBy(item => item.TransactionHash, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evidenceTotal = orderedEvidence.Aggregate(
            BigInteger.Zero, (sum, item) => sum + item.Amount);
        if (evidenceTotal > delta)
        {
            return new PaymentLedgerEffects(
                observedBalance,
                [new LedgerPayment(delta, state.Balance, observedBalance, null, Unattributed: true)],
                delta,
                EvidenceExceedsBalanceDelta: true);
        }

        var payments = new List<LedgerPayment>(orderedEvidence.Length + 1);
        var previous = state.Balance;
        foreach (var item in orderedEvidence)
        {
            var after = previous + item.Amount;
            payments.Add(new LedgerPayment(item.Amount, previous, after, item.TransactionHash, Unattributed: false));
            previous = after;
        }

        var residual = delta - evidenceTotal;
        if (residual > BigInteger.Zero)
            payments.Add(new LedgerPayment(residual, previous, observedBalance, null, Unattributed: true));

        return new PaymentLedgerEffects(observedBalance, payments, residual, EvidenceExceedsBalanceDelta: false);
    }
}
