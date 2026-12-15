// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public sealed record VaultDeployment(string? Factory, string? InitCodeHash)
{
    public bool TryValidate(IAddressCodec addresses, out string error)
    {
        var factoryIsValid = TryValidateFactory(addresses, out var factoryError);
        var hashIsValid = TryValidateInitCodeHash(out var hashError);
        error = string.Join(" ", new[] { factoryError, hashError }.Where(message => message.Length > 0));
        return factoryIsValid && hashIsValid;
    }

    public bool TryValidateFactory(IAddressCodec addresses, out string error)
    {
        if (string.IsNullOrWhiteSpace(Factory))
        {
            error = "Set a non-zero factory address in BTCPAY_MCPAY_<CHAIN>_FACTORY.";
            return false;
        }

        if (!addresses.TryParse(Factory, out var canonical, out error))
            return false;
        if (addresses.IsZero(canonical))
        {
            error = "Set a non-zero factory address in BTCPAY_MCPAY_<CHAIN>_FACTORY.";
            return false;
        }

        error = "";
        return true;
    }

    public bool TryValidateInitCodeHash(out string error)
    {
        if (string.IsNullOrWhiteSpace(InitCodeHash) ||
            !Regex.IsMatch(InitCodeHash, "^0x[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant) ||
            InitCodeHash[2..].All(c => c == '0'))
        {
            error = "Set a non-zero 32-byte init-code hash in BTCPAY_MCPAY_<CHAIN>_INIT_CODE_HASH.";
            return false;
        }

        error = "";
        return true;
    }
}

public sealed class ChainOptions
{
    private static readonly TimeSpan GracePollInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TokenSafetyPollInterval = TimeSpan.FromMinutes(1);

    private ChainOptions(
        ChainDescriptor chain,
        VaultDeployment deployment,
        string blockExplorerTxUrl,
        IReadOnlyList<Uri> rpcFallbackUrls,
        int tokenSafetyPollBlocks,
        int multicallChunkSize,
        int maxLogRecipients,
        int catchUpScanBlocks)
    {
        Chain = chain;
        Deployment = deployment;
        BlockExplorerTxUrl = blockExplorerTxUrl;
        RpcFallbackUrls = rpcFallbackUrls;
        GracePollBlocks = BlocksFor(GracePollInterval, chain.Timing.BlockTime);
        TokenSafetyPollBlocks = tokenSafetyPollBlocks;
        MulticallChunkSize = multicallChunkSize;
        MaxLogRecipients = maxLogRecipients;
        CatchUpScanBlocks = catchUpScanBlocks;
        BlockPollInterval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(3).Ticks, chain.Timing.BlockTime.Ticks));
    }

    public ChainDescriptor Chain { get; }
    public VaultDeployment Deployment { get; }
    public string BlockExplorerTxUrl { get; }
    public IReadOnlyList<Uri> RpcFallbackUrls { get; }
    public int GracePollBlocks { get; }
    public int TokenSafetyPollBlocks { get; }
    public int MulticallChunkSize { get; }
    public int MaxLogRecipients { get; }
    public int CatchUpScanBlocks { get; }
    public TimeSpan BlockPollInterval { get; }

    public static ChainOptions From(IConfiguration configuration, ChainDescriptor chain)
    {
        var key = chain.Key.Value.ToUpperInvariant();

        string? Read(string suffix) =>
            configuration[$"BTCPAY_MCPAY_{key}_{suffix}"];

        var factory = Read("FACTORY")?.Trim();
        var initCodeHash = Read("INIT_CODE_HASH")?.Trim();
        factory = string.IsNullOrEmpty(factory) ? null : factory;
        initCodeHash = string.IsNullOrEmpty(initCodeHash) ? null : initCodeHash;

        if ((factory is null) != (initCodeHash is null))
            throw new InvalidOperationException(
                $"Configure both BTCPAY_MCPAY_{key}_FACTORY and BTCPAY_MCPAY_{key}_INIT_CODE_HASH, or neither.");

        var explorerUrl = Read("EXPLORER_TX_URL");
        var fallbackUrls = ParseRpcFallbackUrls(Read("RPC_FALLBACK_URLS"), key);
        var tokenSafetyPollBlocks = ReadPositiveInt(Read("TOKEN_SAFETY_POLL_BLOCKS")) ??
                                    BlocksFor(TokenSafetyPollInterval, chain.Timing.BlockTime);
        var multicallChunkSize = ReadPositiveInt(Read("MULTICALL_CHUNK")) ?? Multicall3.DefaultChunkSize;
        var maxLogRecipients = ReadPositiveInt(Read("MAX_LOG_RECIPIENTS")) ?? 100;
        var catchUpScanBlocks = ReadPositiveInt(Read("CATCH_UP_SCAN_BLOCKS")) ?? 30;

        if (string.IsNullOrWhiteSpace(explorerUrl) || !explorerUrl.Contains("{0}", StringComparison.Ordinal))
            explorerUrl = chain.ExplorerTxUrl;

        var deployment = factory is null
            ? chain.DefaultDeployment
            : new VaultDeployment(factory, initCodeHash);

        return new ChainOptions(
            chain,
            deployment,
            explorerUrl,
            fallbackUrls,
            tokenSafetyPollBlocks,
            multicallChunkSize,
            maxLogRecipients,
            catchUpScanBlocks);
    }

    private static int? ReadPositiveInt(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    private static IReadOnlyList<Uri> ParseRpcFallbackUrls(string? value, string chainKey)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        var urls = new List<Uri>();
        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(item, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(uri.UserInfo))
                throw new FormatException(
                    $"BTCPAY_MCPAY_{chainKey}_RPC_FALLBACK_URLS must contain only absolute HTTP(S) URLs without embedded credentials.");
            if (!urls.Any(existing => string.Equals(existing.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal)))
                urls.Add(uri);
        }

        return urls;
    }

    private static int BlocksFor(TimeSpan duration, TimeSpan blockTime)
    {
        if (blockTime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(blockTime), "Chain block time must be positive.");

        return checked((int)Math.Ceiling(duration.Ticks / (double)blockTime.Ticks));
    }
}
