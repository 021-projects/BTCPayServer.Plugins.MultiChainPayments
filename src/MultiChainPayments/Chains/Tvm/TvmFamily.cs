// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;

public sealed class TvmFamily(
    IEvmEndpointFactory endpoints,
    FungibleTokenCatalog tokenCatalog,
    ChainOptionsRegistry chainOptions) : IChainFamily
{
    public const string TronMulticall3Address = "TEazPvZwDjDtFeJupyo7QunvnrnUjPH8ED";

    public ChainFamily Family => ChainFamily.Tvm;

    public IAddressCodec Addresses => TvmAddressCodec.Instance;
    public IVaultAddressDeriver Vaults { get; } = new Create2Deriver(0x41, TvmAddressCodec.Instance);
    public IPaymentLinkBuilder Links { get; } = new TvmPaymentLinkBuilder();
    public ITxHashFormat TxHashes { get; } = TvmTxHashFormat.Instance;

    public IChainClient CreateClient(
        ChainDescriptor chain,
        Uri rpcUrl,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
    {
        if (chain.Family != Family)
            throw new ArgumentException($"Chain '{chain.Key}' is not a TVM chain.", nameof(chain));
        if (chain.NetworkId == 0)
            throw new ArgumentException($"Chain '{chain.Key}' has an invalid network ID.", nameof(chain));

        var options = chainOptions.Get(chain);
        var trackedTokens = tokenCatalog.GetTokens()
            .Where(token => string.Equals(token.ChainKey, chain.Key.Value, StringComparison.Ordinal))
            .Select(token => AssetId.FungibleToken(
                "0x" + TvmAddressCodec.Instance.ToHex(token.SmartContractAddress),
                EvmAddressCodec.Instance))
            .ToArray();
        var endpoint = endpoints.Create(
            rpcUrl,
            options.MulticallChunkSize,
            "0x" + TvmAddressCodec.Instance.ToHex(TronMulticall3Address),
            rpcHeaders);
        return new TvmChainClient(
            new EvmChainClient(
                chain, endpoint, EvmAddressCodec.Instance, chain.NetworkId,
                NativeDepositDiscovery.BlockScan, trackedTokens, options.MaxLogRecipients),
            TvmAddressCodec.Instance);
    }

    private sealed class TvmPaymentLinkBuilder : IPaymentLinkBuilder
    {
        public string? Build(
            ChainDescriptor chain,
            AssetDescriptor asset,
            string? destination,
            ulong? networkId,
            BigInteger due)
        {
            if (!asset.Id.IsNative ||
                !TvmAddressCodec.Instance.TryParse(destination, out var address, out _))
                return null;

            var link = "tron:" + address;
            return due > BigInteger.Zero
                ? $"{link}?amount={due.ToString(CultureInfo.InvariantCulture)}"
                : link;
        }
    }

    private sealed class TvmTxHashFormat : ITxHashFormat
    {
        public static TvmTxHashFormat Instance { get; } = new();

        public bool IsValid(string transactionHash)
        {
            var hash = transactionHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? transactionHash.AsSpan(2)
                : transactionHash.AsSpan();
            if (hash.Length != 64)
                return false;
            foreach (var character in hash)
                if (!Uri.IsHexDigit(character))
                    return false;
            return true;
        }
    }
}

public sealed class TvmChainClient(EvmChainClient evm, IHexAddressCodec addresses) : IChainClient
{
    public ChainCapabilities Capabilities => evm.Capabilities;
    public Task VerifyNetwork(CancellationToken ct = default) => evm.VerifyNetwork(ct);
    public Task<HeadInfo> GetHead(CancellationToken ct = default) => evm.GetHead(ct);

    public Task<IReadOnlyDictionary<long, string>> GetBlockHashes(
        IReadOnlyList<long> numbers,
        CancellationToken ct = default) => evm.GetBlockHashes(numbers, ct);

    public async Task<Observation> ObserveBalances(
        IReadOnlyList<BalanceRequest> requests,
        CancellationToken ct = default)
    {
        var observation = await evm.ObserveBalances(requests.Select(ToRpcRequest).ToArray(), ct);
        return new Observation(observation.Balances.Select((balance, index) =>
            balance with { Request = requests[index] }).ToArray());
    }

    public Task<IReadOnlyList<AccountKind>> GetAccountKinds(
        IReadOnlyList<string> addressesToCheck,
        CancellationToken ct = default) =>
        evm.GetAccountKinds(addressesToCheck.Select(ToRpcAddress).ToArray(), ct);

    public Task<IReadOnlyList<bool>> GetVaultUsage(
        IReadOnlyList<string> addressesToCheck,
        CancellationToken ct = default,
        IReadOnlySet<AssetId>? excludedAssets = null) =>
        evm.GetVaultUsage(
            addressesToCheck.Select(ToRpcAddress).ToArray(),
            ct,
            excludedAssets?.Select(ToRpcAsset).ToHashSet());

    public async Task<IReadOnlyList<IncomingTransfer>> ScanIncoming(
        long from,
        long to,
        WatchedSet watched,
        CancellationToken ct = default)
    {
        var rpcWatched = new WatchedSet(watched.Assets
            .Select(asset => new WatchedAsset(ToRpcAddress(asset.Address), ToRpcAsset(asset.Asset)))
            .ToArray());
        var transfers = await evm.ScanIncoming(from, to, rpcWatched, ct);
        return transfers.Select(transfer => new IncomingTransfer(
            transfer.BlockNumber,
            addresses.FromHex(transfer.Address),
            FromRpcAsset(transfer.Asset),
            NormalizeTransactionHash(transfer.TransactionHash),
            transfer.TransferIndex,
            transfer.Value)).ToArray();
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> ResolveIncomingTransfers(
        string address,
        AssetId asset,
        long lastBalanceBlock,
        long seenBlock,
        CancellationToken ct = default,
        BigInteger? targetAmount = null)
    {
        var transfers = await evm.ResolveIncomingTransfers(
            ToRpcAddress(address), ToRpcAsset(asset), lastBalanceBlock, seenBlock, ct, targetAmount);
        return transfers.Select(transfer => transfer with
        {
            TransactionHash = NormalizeTransactionHash(transfer.TransactionHash)
        }).ToArray();
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> LocateIncomingTransfers(
        string address,
        AssetId asset,
        long afterBlock,
        long throughBlock,
        BigInteger? balanceAtAfterBlock = null,
        CancellationToken ct = default)
    {
        var transfers = await evm.LocateIncomingTransfers(
            ToRpcAddress(address), ToRpcAsset(asset), afterBlock, throughBlock, balanceAtAfterBlock, ct);
        return transfers.Select(transfer => transfer with
        {
            TransactionHash = NormalizeTransactionHash(transfer.TransactionHash)
        }).ToArray();
    }

    public Task<TokenMetadata> GetTokenMetadata(string contract, CancellationToken ct = default) =>
        evm.GetTokenMetadata(ToRpcAddress(contract), ct);

    private BalanceRequest ToRpcRequest(BalanceRequest request) =>
        new(ToRpcAddress(request.Address), ToRpcAsset(request.Asset));

    private string ToRpcAddress(string address) => "0x" + addresses.ToHex(address);

    private AssetId ToRpcAsset(AssetId asset) =>
        asset.IsNative
            ? AssetId.Native
            : AssetId.FungibleToken(ToRpcAddress(asset.ContractAddress!), EvmAddressCodec.Instance);

    private AssetId FromRpcAsset(AssetId asset) =>
        asset.IsNative
            ? AssetId.Native
            : AssetId.FungibleToken(addresses.FromHex(asset.ContractAddress!), addresses);

    private static string NormalizeTransactionHash(string? transactionHash)
    {
        var hash = transactionHash?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true
            ? transactionHash[2..]
            : transactionHash;
        if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new ChainRpcException("TRON RPC returned an invalid transaction hash.");
        return hash.ToLowerInvariant();
    }
}
