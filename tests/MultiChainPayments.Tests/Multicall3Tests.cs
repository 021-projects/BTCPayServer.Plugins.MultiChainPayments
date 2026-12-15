using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class Multicall3Tests
{
    private const string Target = "0x0000000000000000000000000000000000000001";

    [Fact]
    public void Aggregate3EncodingMatchesGoldenBytes()
    {
        var call = new CallRequest(Target, [0xde, 0xad]);
        var expected = "0x82ad56cb" +
            WordHex(32) + WordHex(1) + WordHex(32) +
            WordHex(1) + WordHex(1) + WordHex(96) +
            WordHex(2) + "dead" + new string('0', 60);

        Assert.Equal(expected, SolidityAbi.ToHex(Multicall3.EncodeAggregate3([call])));
    }

    [Fact]
    public void Aggregate3DecodesGoldenBytesAndRejectsMismatchedOrTruncatedResults()
    {
        var encoded = EncodeResults([new byte[] { 0xde, 0xad, 0xbe, 0xef }]);

        var result = Multicall3.DecodeAggregate3(encoded, 1);

        Assert.True(result[0].Success);
        Assert.Equal([0xde, 0xad, 0xbe, 0xef], result[0].Data);
        Assert.Throws<ChainRpcException>(() => Multicall3.DecodeAggregate3(EncodeResults([]), 1));
        Assert.Throws<ChainRpcException>(() => Multicall3.DecodeAggregate3("0x", 1));
    }

    [Fact]
    public async Task Aggregate3ChunksCallsAtConfiguredLimit()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetCodeCall = (_, _, _) => Task.FromResult("0x01")
        };
        var chunkCounts = new List<int>();
        rpc.CallCall = (_, data, _, _) =>
        {
            var count = (int)new BigInteger(data.AsSpan(36, 32), isUnsigned: true, isBigEndian: true);
            chunkCounts.Add(count);
            return Task.FromResult(EncodeResults(Enumerable.Repeat(new byte[] { 0x2a }, count).ToArray()));
        };
        var multicall = new Multicall3(rpc, chunkSize: 2);

        var results = await multicall.Aggregate3(Enumerable.Range(0, 5)
            .Select(_ => new CallRequest(Target, [0x01])).ToList(),
            ct: TestContext.Current.CancellationToken);

        Assert.Equal([2, 2, 1], chunkCounts);
        Assert.Equal(5, results.Count);
        Assert.All(results, result => Assert.True(result.Success));
    }

    [Fact]
    public async Task Aggregate3FallsBackToBatchWhenContractIsUndeployed()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetCodeCall = (_, _, _) => Task.FromResult("0x")
        };
        IReadOnlyList<CallRequest>? batch = null;
        rpc.CallBatchCall = (calls, _, _) =>
        {
            batch = calls;
            return Task.FromResult<IReadOnlyList<CallResult>>(
                calls.Select(_ => new CallResult(true, [0x01])).ToList());
        };
        var multicall = new Multicall3(rpc);
        var calls = new[] { new CallRequest(Target, [0x01]), new CallRequest(Target, [0x02]) };

        var results = await multicall.Aggregate3(calls, BlockTag.At(42), TestContext.Current.CancellationToken);

        Assert.Equal(calls, batch);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.True(result.Success));
    }

    private static string EncodeResults(IReadOnlyList<byte[]> values)
    {
        var elements = values.Select(value => SolidityAbi.Concat(
            SolidityAbi.Word(true),
            SolidityAbi.Word(64),
            SolidityAbi.Word(value.Length),
            value.Length % 32 == 0 ? value : value.Concat(new byte[32 - value.Length % 32]).ToArray())).ToList();
        var offsets = new List<byte[]>();
        var cursor = values.Count * 32;
        foreach (var element in elements)
        {
            offsets.Add(SolidityAbi.Word(cursor));
            cursor += element.Length;
        }

        return SolidityAbi.ToHex(SolidityAbi.Concat(
            SolidityAbi.Word(32),
            SolidityAbi.Word(values.Count),
            SolidityAbi.Concat([.. offsets]),
            SolidityAbi.Concat([.. elements])));
    }

    private static string WordHex(int value) =>
        value.ToString("x").PadLeft(64, '0');
}
