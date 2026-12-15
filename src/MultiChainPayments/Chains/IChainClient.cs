// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public interface IChainClient
{
    Task VerifyNetwork(CancellationToken ct = default);
    Task<HeadInfo> GetHead(CancellationToken ct = default);
    Task<IReadOnlyDictionary<long, string>> GetBlockHashes(IReadOnlyList<long> numbers, CancellationToken ct = default);
    Task<Observation> ObserveBalances(IReadOnlyList<BalanceRequest> requests, CancellationToken ct = default);
    Task<IReadOnlyList<AccountKind>> GetAccountKinds(IReadOnlyList<string> addresses, CancellationToken ct = default);
    ChainCapabilities Capabilities { get; }
    Task<IReadOnlyList<bool>> GetVaultUsage(
        IReadOnlyList<string> addresses,
        CancellationToken ct = default,
        IReadOnlySet<AssetId>? excludedAssets = null);
    Task<IReadOnlyList<IncomingTransfer>> ScanIncoming(long from, long to, WatchedSet watched, CancellationToken ct = default);
    /// <summary>
    /// Best-effort attribution of balance increases in (afterBlock, throughBlock]. Results may omit transfers
    /// that cannot be proven and do not establish completeness; returned transfers must have raised the balance.
    /// </summary>
    Task<IReadOnlyList<ResolvedTransfer>> LocateIncomingTransfers(
        string address,
        AssetId asset,
        long afterBlock,
        long throughBlock,
        BigInteger? balanceAtAfterBlock = null,
        CancellationToken ct = default);
    /// <summary>
    /// Resolves transfers in (lastBalanceBlock, seenBlock]. Native clients may scan backward and stop when
    /// <paramref name="targetAmount"/> is covered.
    /// </summary>
    Task<IReadOnlyList<ResolvedTransfer>> ResolveIncomingTransfers(
        string address,
        AssetId asset,
        long lastBalanceBlock,
        long seenBlock,
        CancellationToken ct = default,
        BigInteger? targetAmount = null);
    Task<TokenMetadata> GetTokenMetadata(string contract, CancellationToken ct = default);
}

public readonly record struct HeadInfo(long Number, string Hash);
public sealed record ObservedBalance(BalanceRequest Request, BalanceResult Balance, long Position);
public sealed record Observation(IReadOnlyList<ObservedBalance> Balances);
public abstract record ChainFinality;
public sealed record Probabilistic(int Confirmations) : ChainFinality;
public sealed record Final : ChainFinality;
public enum NativeDepositDiscovery { BalanceHistory, BlockScan }
public sealed record ChainCapabilities(
    ChainFinality Finality,
    NativeDepositDiscovery NativeDiscovery);
public sealed record WatchedAsset(string Address, AssetId Asset);
public sealed record WatchedSet(IReadOnlyList<WatchedAsset> Assets);
public sealed record IncomingTransfer(
    long BlockNumber,
    string Address,
    AssetId Asset,
    string? TransactionHash = null,
    long? TransferIndex = null,
    BigInteger? Value = null);
public sealed record ResolvedTransfer(string TransactionHash, BigInteger Value, long? TransferIndex = null);
public sealed record TokenMetadata(int Decimals);

public interface IChainFamily
{
    ChainFamily Family { get; }
    IAddressCodec Addresses { get; }
    IVaultAddressDeriver Vaults { get; }
    IPaymentLinkBuilder Links { get; }
    ITxHashFormat TxHashes { get; }
    IChainClient CreateClient(
        ChainDescriptor chain,
        Uri rpcUrl,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null);
}

public interface IPaymentLinkBuilder
{
    string? Build(ChainDescriptor chain, AssetDescriptor asset, string? destination, ulong? networkId, System.Numerics.BigInteger due);
}

public interface ITxHashFormat
{
    bool IsValid(string transactionHash);
}

public sealed class ChainFamilyRegistry(IEnumerable<IChainFamily> families)
{
    private readonly IReadOnlyDictionary<ChainFamily, IChainFamily> _families =
        families.ToDictionary(family => family.Family);

    public IChainFamily Get(ChainDescriptor chain) =>
        _families.TryGetValue(chain.Family, out var family)
            ? family
            : throw new NotSupportedException($"Chain family '{chain.Family}' is not registered.");
}

public sealed class ChainOptionsRegistry(IEnumerable<ChainOptions> options)
{
    private readonly IReadOnlyDictionary<ChainKey, ChainOptions> _options =
        options.ToDictionary(option => option.Chain.Key);

    public ChainOptions Get(ChainDescriptor chain) =>
        _options.TryGetValue(chain.Key, out var options)
            ? options
            : throw new KeyNotFoundException($"Options for chain '{chain.Key}' are not registered.");
}
