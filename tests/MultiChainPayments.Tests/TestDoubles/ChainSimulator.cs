using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace MultiChainPayments.Tests.TestDoubles;

public class FakeChain : IChainClient
{
    private readonly Dictionary<(string Address, string Asset), BigInteger> _balances = new();
    private readonly HashSet<(string Address, string Asset)> _failedBalanceReads = [];
    private readonly HashSet<AssetId> _failedVaultUsageAssets = [];
    private readonly Dictionary<string, AccountKind> _accountKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _vaultUsage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _blockHashes = new();
    private readonly Dictionary<long, List<IncomingTransfer>> _incoming = new();
    private readonly Dictionary<(string Address, string Asset), List<string>> _transactionHashes = new();
    private readonly Dictionary<(string Address, string Asset), List<ResolvedTransfer>> _resolvedTransfers = new();
    private readonly Dictionary<string, TokenMetadata> _tokenMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _operationCounts = new(StringComparer.Ordinal);

    public long Head { get; set; }
    public string HeadHash { get; set; } = "head";
    public long HeadLagBlocks { get; set; }
    public ChainCapabilities Capabilities { get; set; } = new(
        new Probabilistic(1), NativeDepositDiscovery.BlockScan);
    public TimeSpan Latency { get; set; }
    public Func<string, Exception?>? Failure { get; set; }
    public Func<BalanceRequest, int, long>? ObservationPosition { get; set; }
    public Dictionary<string, string> VaultCode { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IAddressCodec? AddressCodec { get; set; }
    public List<IReadOnlyList<string>> VaultUsageBatches { get; } = [];
    public List<(long From, long To)> IncomingScanRanges { get; } = [];
    public List<IReadOnlyList<long>> BlockHashRequests { get; } = [];
    public List<IReadOnlyDictionary<long, string>> BlockHashResponses { get; } = [];
    public List<long> ObservedPositions { get; } = [];
    public IReadOnlyDictionary<string, int> OperationCounts => _operationCounts;
    public bool NonArchiveMode { get; set; } = true;

    public void SetBalance(string address, AssetId asset, BigInteger value) =>
        _balances[(BalanceAddress(address), AssetKey(asset))] = value;

    public BigInteger GetBalance(string address, AssetId asset) =>
        _balances.GetValueOrDefault((BalanceAddress(address), AssetKey(asset)));

    public void SetBalanceReadFailure(string address, AssetId asset, bool failed = true)
    {
        var key = (BalanceAddress(address), AssetKey(asset));
        if (failed)
            _failedBalanceReads.Add(key);
        else
            _failedBalanceReads.Remove(key);
    }

    public void SetAccountKind(string address, AccountKind kind) => _accountKinds[address] = kind;

    public void SetVaultUsage(string address, bool used) => _vaultUsage[address] = used;

    public void SetVaultUsageBalanceFailure(AssetId asset, bool failed = true)
    {
        if (failed)
            _failedVaultUsageAssets.Add(asset);
        else
            _failedVaultUsageAssets.Remove(asset);
    }

    public void SetBlockHash(long number, string hash) => _blockHashes[number] = hash;

    public void ReorgBlock(long number, string replacementHash) => SetBlockHash(number, replacementHash);

    public void AddIncoming(IncomingTransfer transfer)
    {
        if (!_incoming.TryGetValue(transfer.BlockNumber, out var block))
            _incoming[transfer.BlockNumber] = block = [];
        block.Add(transfer);
    }

    public void AddFeeOnTransferIncoming(
        long blockNumber,
        string address,
        AssetId asset,
        string transactionHash,
        BigInteger grossAmount,
        BigInteger receivedAmount,
        long? transferIndex = null)
    {
        if (grossAmount <= BigInteger.Zero || receivedAmount <= BigInteger.Zero || receivedAmount > grossAmount)
            throw new ArgumentOutOfRangeException(nameof(receivedAmount));

        AddIncoming(new IncomingTransfer(
            blockNumber, address, asset, transactionHash, transferIndex, receivedAmount));
        SetBalance(address, asset, GetBalance(address, asset) + receivedAmount);
    }

    public void AddSweep(string address, AssetId asset, BigInteger amount) =>
        SetBalance(address, asset, BigInteger.Max(BigInteger.Zero, GetBalance(address, asset) - amount));

    public void SetTransactionHashes(string address, AssetId asset, params string[] hashes) =>
        _transactionHashes[(BalanceAddress(address), AssetKey(asset))] = [.. hashes];

    public void SetResolvedTransfers(string address, AssetId asset, params ResolvedTransfer[] transfers) =>
        _resolvedTransfers[(BalanceAddress(address), AssetKey(asset))] = [.. transfers];

    public void SetTokenMetadata(string contract, TokenMetadata metadata) => _tokenMetadata[contract] = metadata;

    public Task VerifyNetwork(CancellationToken ct = default) => Run("VerifyNetwork", ct);

    public async Task<HeadInfo> GetHead(CancellationToken ct = default)
    {
        await Run("GetHead", ct);
        var number = Math.Max(0, Head - Math.Max(0, HeadLagBlocks));
        var hash = number == Head ? HeadHash : _blockHashes.GetValueOrDefault(number, $"block-{number}");
        return new HeadInfo(number, hash);
    }

    public async Task<IReadOnlyDictionary<long, string>> GetBlockHashes(
        IReadOnlyList<long> numbers, CancellationToken ct = default)
    {
        await Run("GetBlockHashes", ct);
        BlockHashRequests.Add(numbers.ToArray());
        IReadOnlyDictionary<long, string> result = numbers.Where(_blockHashes.ContainsKey)
            .ToDictionary(number => number, number => _blockHashes[number]);
        BlockHashResponses.Add(result);
        return result;
    }

    public async Task<Observation> ObserveBalances(
        IReadOnlyList<BalanceRequest> requests, CancellationToken ct = default)
    {
        await Run("ObserveBalances", ct);
        var balances = requests.Select((request, index) =>
        {
            var key = (BalanceAddress(request.Address), AssetKey(request.Asset));
            var result = _failedBalanceReads.Contains(key)
                ? new BalanceResult(false, BigInteger.Zero, "0x")
                : new BalanceResult(true, _balances.GetValueOrDefault(key));
            var position = ObservationPosition?.Invoke(request, index) ??
                           Head;
            ObservedPositions.Add(position);
            return new ObservedBalance(request, result, position);
        }).ToArray();
        return new Observation(balances);
    }

    public async Task<IReadOnlyList<AccountKind>> GetAccountKinds(
        IReadOnlyList<string> addresses, CancellationToken ct = default)
    {
        await Run("GetAccountKinds", ct);
        return addresses.Select(address =>
        {
            if (_accountKinds.TryGetValue(address, out var kind))
                return kind;
            return VaultCode.TryGetValue(address, out var code)
                ? (AddressCodec?.ClassifyCode(code) ??
                   (string.IsNullOrEmpty(code) ? AccountKind.Eoa : AccountKind.Contract))
                : AccountKind.Eoa;
        }).ToArray();
    }

    public async Task<IReadOnlyList<bool>> GetVaultUsage(
        IReadOnlyList<string> addresses,
        CancellationToken ct = default,
        IReadOnlySet<AssetId>? excludedAssets = null)
    {
        await Run("GetVaultUsage", ct);
        VaultUsageBatches.Add(addresses.ToArray());
        var failedAsset = _failedVaultUsageAssets.FirstOrDefault(asset => excludedAssets?.Contains(asset) != true);
        if (_failedVaultUsageAssets.Contains(failedAsset) && excludedAssets?.Contains(failedAsset) != true)
            throw new AssetBalanceReadException(failedAsset,
                addresses.Select(address => new BalanceReadFailure(address, "simulated failure")).ToArray());
        return addresses.Select(address => _vaultUsage.GetValueOrDefault(address)).ToArray();
    }

    public async Task<IReadOnlyList<IncomingTransfer>> ScanIncoming(
        long from, long to, WatchedSet watched, CancellationToken ct = default)
    {
        await Run("ScanIncoming", ct);
        IncomingScanRanges.Add((from, to));
        var keys = watched.Assets.Select(item =>
            (BalanceAddress(item.Address), AssetKey(item.Asset))).ToHashSet();
        return _incoming.Where(pair => pair.Key >= from && pair.Key <= to)
            .SelectMany(pair => pair.Value)
            .Where(item => keys.Contains((BalanceAddress(item.Address), AssetKey(item.Asset))))
            .ToArray();
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> ResolveIncomingTransfers(
        string address,
        AssetId asset,
        long lastBalanceBlock,
        long seenBlock,
        CancellationToken ct = default,
        BigInteger? targetAmount = null)
    {
        await Run("ResolveIncomingTransfers", ct);
        if (_resolvedTransfers.TryGetValue((BalanceAddress(address), AssetKey(asset)), out var transfers))
            return transfers;
        if (targetAmount is { } amount && amount > BigInteger.Zero)
            return [];
        return _transactionHashes.TryGetValue((BalanceAddress(address), AssetKey(asset)), out var hashes) &&
               hashes.Count == 1
            ? [new ResolvedTransfer(hashes[0], BigInteger.Zero)]
            : [];
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> LocateIncomingTransfers(
        string address,
        AssetId asset,
        long afterBlock,
        long throughBlock,
        BigInteger? balanceAtAfterBlock = null,
        CancellationToken ct = default)
    {
        await Run("LocateIncomingTransfers", ct);
        if (_resolvedTransfers.TryGetValue((BalanceAddress(address), AssetKey(asset)), out var transfers))
            return transfers;
        return _transactionHashes.TryGetValue((BalanceAddress(address), AssetKey(asset)), out var hashes) &&
               hashes.Count == 1
            ? [new ResolvedTransfer(hashes[0], BigInteger.Zero)]
            : [];
    }

    public async Task<TokenMetadata> GetTokenMetadata(string contract, CancellationToken ct = default)
    {
        await Run("GetTokenMetadata", ct);
        return _tokenMetadata.TryGetValue(contract, out var metadata)
            ? metadata
            : throw new KeyNotFoundException($"No metadata for token {contract}.");
    }

    public Task<BigInteger> ReadBalanceAtBlock(
        string address, AssetId asset, long blockNumber, CancellationToken ct = default)
    {
        if (NonArchiveMode)
            throw new ChainRpcException($"Historical balance read at block {blockNumber} is unavailable.");
        throw new NotSupportedException("FakeChain models tip-only balance observations.");
    }

    private async Task Run(string operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _operationCounts[operation] = _operationCounts.GetValueOrDefault(operation) + 1;
        if (Latency > TimeSpan.Zero)
            await Task.Delay(Latency, ct);
        if (Failure?.Invoke(operation) is { } exception)
            throw exception;
    }

    private static string AssetKey(AssetId asset) => asset.Key.ToLowerInvariant();
    private static string BalanceAddress(string address) => address.ToLowerInvariant();
}

public sealed class ChainSimulator : FakeChain { }
