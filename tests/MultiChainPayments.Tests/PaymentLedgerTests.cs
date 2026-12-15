using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class PaymentLedgerTests
{
    [Fact]
    public void ApplyOrdersEvidenceAndCreatesOneResidualPayment()
    {
        var result = PaymentLedger.Apply(
            new PaymentLedgerState(100),
            175,
            [
                new PaymentEvidence("tx-b", 25, 2),
                new PaymentEvidence("tx-a", 30, 1)
            ]);

        Assert.Equal(new BigInteger(175), result.Balance);
        Assert.Equal(new BigInteger(20), result.UnattributedResidual);
        Assert.False(result.EvidenceExceedsBalanceDelta);
        Assert.Collection(result.Payments,
            payment =>
            {
                Assert.Equal("tx-a", payment.TransactionHash);
                Assert.Equal(new BigInteger(30), payment.Amount);
                Assert.Equal(new BigInteger(130), payment.BalanceAfter);
                Assert.False(payment.Unattributed);
            },
            payment =>
            {
                Assert.Equal("tx-b", payment.TransactionHash);
                Assert.Equal(new BigInteger(25), payment.Amount);
                Assert.Equal(new BigInteger(155), payment.BalanceAfter);
            },
            payment =>
            {
                Assert.Null(payment.TransactionHash);
                Assert.Equal(new BigInteger(20), payment.Amount);
                Assert.Equal(new BigInteger(175), payment.BalanceAfter);
                Assert.True(payment.Unattributed);
            });
    }

    [Fact]
    public void ApplyMergesRepeatedTransactionEvidenceCaseInsensitively()
    {
        var result = PaymentLedger.Apply(
            new PaymentLedgerState(BigInteger.Zero),
            50,
            [
                new PaymentEvidence("0xAbC", 15, 3),
                new PaymentEvidence("0xabc", 20, 1),
                new PaymentEvidence("", 100, 0),
                new PaymentEvidence("tx-zero", BigInteger.Zero, 0)
            ]);

        Assert.Equal(2, result.Payments.Count);
        var payment = result.Payments[0];
        Assert.Equal("0xAbC", payment.TransactionHash);
        Assert.Equal(new BigInteger(35), payment.Amount);
        Assert.Equal(new BigInteger(15), result.UnattributedResidual);
        Assert.True(result.Payments[1].Unattributed);
        Assert.Equal(new BigInteger(15), result.Payments[1].Amount);
    }

    [Fact]
    public void ApplyDoesNotOverCreditWhenEvidenceExceedsTheBalanceDelta()
    {
        var result = PaymentLedger.Apply(
            new PaymentLedgerState(90),
            100,
            [new PaymentEvidence("tx-a", 7), new PaymentEvidence("tx-b", 8)]);

        var payment = Assert.Single(result.Payments);
        Assert.True(result.EvidenceExceedsBalanceDelta);
        Assert.Equal(new BigInteger(10), result.UnattributedResidual);
        Assert.Equal(new BigInteger(10), payment.Amount);
        Assert.Null(payment.TransactionHash);
        Assert.True(payment.Unattributed);
    }

    [Fact]
    public void ApplyIsIdempotentAtTheObservedBalance()
    {
        var evidence = new[] { new PaymentEvidence("tx-a", 40) };
        var first = PaymentLedger.Apply(new PaymentLedgerState(10), 50, evidence);
        var retry = PaymentLedger.Apply(new PaymentLedgerState(first.Balance), 50, evidence);

        Assert.Single(first.Payments);
        Assert.Empty(retry.Payments);
        Assert.Equal(BigInteger.Zero, retry.UnattributedResidual);
    }

    [Fact]
    public void RandomizedLedgerEffectsNeverCreditMoreThanTheObservedDelta()
    {
        var random = new Random(2317);
        for (var iteration = 0; iteration < 500; iteration++)
        {
            var previous = new BigInteger(random.Next(0, 1_000_000));
            var delta = new BigInteger(random.Next(1, 100_000));
            var evidence = Enumerable.Range(0, random.Next(0, 8))
                .Select(index => new PaymentEvidence(
                    $"tx-{iteration}-{index}",
                    new BigInteger(random.Next(1, 30_000)),
                    index))
                .ToArray();

            var result = PaymentLedger.Apply(new PaymentLedgerState(previous), previous + delta, evidence);
            var credited = result.Payments.Aggregate(
                BigInteger.Zero, (sum, payment) => sum + payment.Amount);

            Assert.Equal(delta, credited);
            Assert.True(credited <= delta);
            Assert.Equal(previous + delta, result.Balance);
        }
    }
}
