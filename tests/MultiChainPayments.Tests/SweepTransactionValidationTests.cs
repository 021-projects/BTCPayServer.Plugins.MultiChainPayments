using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class SweepTransactionValidationTests
{
    private const string Factory = "0x2222222222222222222222222222222222222222";
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private static readonly ISweepTransactionValidator Validator = new SweepTransactionValidator();
    private static readonly string SweepInput =
        "0x" + Convert.ToHexString(SolidityAbi.Selector("sweep(uint96[],address[],uint256[][])"));
    private static readonly string SweepToInput =
        "0x" + Convert.ToHexString(SolidityAbi.Selector("sweepTo(address,uint96[],address[],uint256[][])"));

    [Fact]
    public void AcceptsSweepFromConfiguredWalletToFactory()
    {
        var transaction = CreateTransaction();

        Assert.True(Validator.TryValidate(
            EvmAddressCodec.Instance, Factory, Wallet, transaction, out var sender));
        Assert.Equal(Wallet, sender);
    }

    [Fact]
    public void AcceptsSweepToFromConfiguredWalletToFactory()
    {
        var transaction = CreateTransaction() with { Input = SweepToInput };

        Assert.True(Validator.TryValidate(
            EvmAddressCodec.Instance, Factory, Wallet, transaction, out var sender));
        Assert.Equal(Wallet, sender);
    }

    [Fact]
    public void AcceptsRedeemDelegationsFromConfiguredDelegator()
    {
        var callData = SolidityAbi.FromHex(SweepInput);
        var transaction = CreateTransaction() with
        {
            From = "0x4444444444444444444444444444444444444444",
            To = "0x5555555555555555555555555555555555555555",
            Input = EncodeRedeemDelegations(Wallet, Factory, callData, 0)
        };

        Assert.True(Validator.TryValidate(
            EvmAddressCodec.Instance, Factory, Wallet, transaction, out var sender));
        Assert.Equal(Wallet, sender);
    }

    [Fact]
    public void AcceptsExecuteBatchFromConfiguredWallet()
    {
        var transaction = CreateTransaction() with
        {
            To = "0x5555555555555555555555555555555555555555",
            Input = EncodeExecute(1, EncodeBatch(Factory, SolidityAbi.FromHex(SweepInput)))
        };

        Assert.True(Validator.TryValidate(
            EvmAddressCodec.Instance, Factory, Wallet, transaction, out var sender));
        Assert.Equal(Wallet, sender);
    }

    [Fact]
    public void RejectsDelegatedCallsWithWrongDelegatorTargetOrSelector()
    {
        var sweepData = SolidityAbi.FromHex(SweepInput);
        AssertRejected(CreateTransaction() with
        {
            Input = EncodeRedeemDelegations(
                "0x4444444444444444444444444444444444444444", Factory, sweepData, 0)
        });
        AssertRejected(CreateTransaction() with
        {
            Input = EncodeExecute(0, EncodePackedCall(
                "0x3333333333333333333333333333333333333333", sweepData))
        });
        AssertRejected(CreateTransaction() with
        {
            Input = EncodeExecute(0, EncodePackedCall(Factory, [0xde, 0xad, 0xbe, 0xef]))
        });
    }

    [Fact]
    public void RejectsTransactionsWithWrongRecipientSenderOrSelector()
    {
        AssertRejected(CreateTransaction() with
        {
            To = "0x3333333333333333333333333333333333333333"
        });
        AssertRejected(CreateTransaction() with
        {
            From = "0x4444444444444444444444444444444444444444"
        });
        AssertRejected(CreateTransaction() with { Input = "0xdeadbeef" });
    }

    [Fact]
    public void AcceptsHexAddressesFromTvmRpcResponses()
    {
        var addresses = TvmAddressCodec.Instance;
        var factory = addresses.FromHex(Factory[2..]);
        var wallet = addresses.FromHex(Wallet[2..]);
        var transaction = new TransactionInfo(
            "hash",
            "0x" + addresses.ToHex(wallet),
            null,
            null,
            "0x" + addresses.ToHex(factory),
            SweepInput);

        Assert.True(Validator.TryValidate(
            addresses, factory, wallet, transaction, out var sender));
        Assert.Equal(wallet, sender);

        Assert.True(Validator.TryValidate(
            addresses,
            factory,
            wallet,
            transaction with { Input = SweepToInput },
            out sender));
        Assert.Equal(wallet, sender);
    }

    private static TransactionInfo CreateTransaction() =>
        new("hash", Wallet, null, null, Factory, SweepInput);

    private static string EncodeRedeemDelegations(
        string delegator,
        string target,
        byte[] callData,
        byte callType)
    {
        var contexts = EncodeBytesArray([EncodeDelegationContext(delegator)]);
        var mode = new byte[32];
        mode[0] = callType;
        var modes = SolidityAbi.Concat(SolidityAbi.Word(1), mode);
        var executions = EncodeBytesArray([EncodePackedCall(target, callData)]);
        var parameters = SolidityAbi.Concat(
            SolidityAbi.Word(96),
            SolidityAbi.Word(96 + contexts.Length),
            SolidityAbi.Word(96 + contexts.Length + modes.Length),
            contexts,
            modes,
            executions);
        return "0xcef6d209" + Convert.ToHexString(parameters).ToLowerInvariant();
    }

    private static string EncodeExecute(byte callType, byte[] executionCallData)
    {
        var mode = new byte[32];
        mode[0] = callType;
        var parameters = SolidityAbi.Concat(
            mode,
            SolidityAbi.Word(64),
            SolidityAbi.EncodeBytes(executionCallData));
        return "0xe9ae5c53" + Convert.ToHexString(parameters).ToLowerInvariant();
    }

    private static byte[] EncodeDelegationContext(string delegator)
    {
        var caveat = SolidityAbi.Concat(
            SolidityAbi.Word(Factory),
            SolidityAbi.Word(96),
            SolidityAbi.Word(128),
            SolidityAbi.EncodeBytes([]),
            SolidityAbi.EncodeBytes([]));
        var caveats = SolidityAbi.Concat(
            SolidityAbi.Word(1),
            SolidityAbi.Word(32),
            caveat);
        var delegation = SolidityAbi.Concat(
            SolidityAbi.Word(Factory),
            SolidityAbi.Word(delegator),
            new byte[32],
            SolidityAbi.Word(192),
            SolidityAbi.Word(BigInteger.Zero),
            SolidityAbi.Word(192 + caveats.Length),
            caveats,
            SolidityAbi.EncodeBytes([]));
        var delegationArray = SolidityAbi.Concat(
            SolidityAbi.Word(1),
            SolidityAbi.Word(32),
            delegation);
        return SolidityAbi.Concat(SolidityAbi.Word(32), delegationArray);
    }

    private static byte[] EncodePackedCall(string target, byte[] callData) =>
        SolidityAbi.Concat(SolidityAbi.FromHex(target), new byte[32], callData);

    private static byte[] EncodeBatch(string target, byte[] callData)
    {
        var item = SolidityAbi.Concat(
            SolidityAbi.Word(target),
            SolidityAbi.Word(BigInteger.Zero),
            SolidityAbi.Word(96),
            SolidityAbi.EncodeBytes(callData));
        var items = SolidityAbi.Concat(
            SolidityAbi.Word(1),
            SolidityAbi.Word(32),
            item);
        return SolidityAbi.Concat(SolidityAbi.Word(32), items);
    }

    private static byte[] EncodeBytesArray(IReadOnlyList<byte[]> values)
    {
        var offsets = new List<byte[]>();
        var tails = new List<byte[]>();
        var tailLength = 0;
        foreach (var value in values)
        {
            var encoded = SolidityAbi.EncodeBytes(value);
            offsets.Add(SolidityAbi.Word(values.Count * 32 + tailLength));
            tails.Add(encoded);
            tailLength += encoded.Length;
        }

        return SolidityAbi.Concat(
            SolidityAbi.Word(values.Count),
            SolidityAbi.Concat(offsets.ToArray()),
            SolidityAbi.Concat(tails.ToArray()));
    }

    private static void AssertRejected(TransactionInfo transaction)
    {
        Assert.False(Validator.TryValidate(
            EvmAddressCodec.Instance, Factory, Wallet, transaction, out var sender));
        Assert.Equal("", sender);
    }
}
