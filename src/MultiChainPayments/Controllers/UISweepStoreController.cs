// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;

namespace BTCPayServer.Plugins.MultiChainPayments.Controllers;

[Route("stores/{storeId}/mcpay/{chainKey}/sweep")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public sealed class UISweepStoreController(
    ChainRegistry chains,
    ChainOptionsRegistry chainOptions,
    ChainFamilyRegistry chainFamilies,
    IChainStoreSettings chainSettings,
    IStoreEndpointStore endpointStore,
    IDbContextFactory<MultiChainPaymentsDbContext> dbFactory,
    FungibleTokenCatalog tokenCatalog,
    ContentSecurityPolicies contentSecurityPolicies,
    IAntiforgery antiforgery,
    IEvmEndpointFactory endpoints,
    IBalanceReconciler balanceReconciler,
    TimeProvider timeProvider,
    ISweepTransactionValidator sweepTransactionValidator) : Controller
{
    private const string BasePathPlaceholder = "__MCPAY_BASE__";
    private static readonly ConcurrentDictionary<string, TextAsset> TextAssets = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<JavaScriptAsset>> JavaScriptAssets =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string StoreId, string ChainKey), Lazy<string[]>> ScriptHashes = new();
    private static readonly Regex ScriptTagRegex = new(
        @"<script\b(?<attributes>[^>]*)>(?<content>.*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ScriptSourceAttributeRegex = new(
        @"(?:^|\s)src\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly IFileProvider Resources =
        new ManifestEmbeddedFileProvider(typeof(UISweepStoreController).Assembly, "Resources/Sweep");
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    [HttpGet("")]
    public IActionResult Index(string chainKey)
    {
        var store = HttpContext.GetStoreData();
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        var index = Resources.GetFileInfo("sweep/index.html");
        if (!index.Exists)
            return NotFound();

        var basePath = GetSweepBasePath();
        using var reader = new StreamReader(index.CreateReadStream());
        var html = RewriteBasePath(reader.ReadToEnd(), basePath);
        AddScriptHashes(store.Id, chain.Key.Value, html);
        AllowUnsafeStyle();
        Response.SetHeader("CacheControl", "private, no-cache");
        return Content(html, "text/html; charset=utf-8");
    }

    [HttpGet("meta/chain")]
    public async Task<IActionResult> ChainMetadata(string chainKey, CancellationToken cancellationToken)
    {
        var store = HttpContext.GetStoreData();
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        var family = chainFamilies.Get(chain);
        var deployment = chainOptions.Get(chain).Deployment;
        if (!deployment.TryValidate(family.Addresses, out var deploymentError))
            return Problem(detail: deploymentError, statusCode: StatusCodes.Status503ServiceUnavailable);

        if (!family.Addresses.TryParse(deployment.Factory, out var factory, out var factoryError))
            return Problem(detail: factoryError, statusCode: StatusCodes.Status503ServiceUnavailable);

        var config = chainSettings.GetConfig(store, chain);
        var endpoint = string.IsNullOrWhiteSpace(config?.RpcUrl)
            ? await endpointStore.GetEndpoint(store.Id, chain.Key, cancellationToken)
            : null;
        var rpcUrl = string.IsNullOrWhiteSpace(config?.RpcUrl)
            ? endpoint?.RpcUrl ?? ""
            : config.RpcUrl;
        var currentWallet = string.IsNullOrWhiteSpace(config?.Wallet) ? "" : config.Wallet;
        if (!string.IsNullOrWhiteSpace(currentWallet) &&
            !family.Addresses.TryParseWallet(currentWallet, out currentWallet, out var walletError))
            return Problem(detail: walletError, statusCode: StatusCodes.Status503ServiceUnavailable);

        return Json(new SweepChainMetaResponse(
            chain.NetworkId,
            chain.DisplayName,
            chain.Family.ToString(),
            rpcUrl,
            factory,
            deployment.InitCodeHash!,
            currentWallet,
            new SweepNativeAssetMeta(
                GetNativeSvg(chain.Native.LogoDataUri),
                chain.Native.Code,
                chain.Native.Decimals)));
    }

    [HttpGet("meta/coins")]
    public async Task<IActionResult> CoinsMetadata(string chainKey, CancellationToken cancellationToken)
    {
        var store = HttpContext.GetStoreData();
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.VaultAssets.AsNoTracking()
            .Where(asset =>
                asset.Vault.Scope.StoreId == store.Id &&
                asset.Vault.Scope.ChainKey == chain.Key &&
                asset.Vault.Scope.Active &&
                asset.LastObservedBalance > BigInteger.Zero)
            .OrderBy(asset => asset.Vault.Idx)
            .ThenBy(asset => asset.Asset)
            .Select(asset => new CoinBalanceRow(
                asset.VaultId,
                asset.Vault.Idx,
                asset.Vault.Address,
                asset.Asset,
                asset.LastObservedBalance))
            .ToListAsync(cancellationToken);

        var requestToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken!;
        if (rows.Count == 0)
            return Json(new SweepCoinsMetaResponse([], [], [], [], requestToken));

        var family = chainFamilies.Get(chain);
        var catalogTokens = tokenCatalog.GetTokens()
            .Where(token => token.ChainKey == chain.Key.Value)
            .ToDictionary(token => token.SmartContractAddress, StringComparer.Ordinal);

        var tokenIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var tokens = new List<SweepCoinTokenMeta>();
        var decimalsByAsset = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var asset = AssetId.FromKey(row.Asset, family.Addresses);
            if (tokenIndexes.ContainsKey(asset.Key))
                continue;

            var index = tokens.Count;
            tokenIndexes.Add(asset.Key, index);
            if (asset.IsNative)
            {
                tokens.Add(new SweepCoinTokenMeta(
                    family.Addresses.ZeroAddress,
                    GetNativeSvg(chain.Native.LogoDataUri),
                    chain.Native.Code));
                decimalsByAsset.Add(asset.Key, chain.Native.Decimals);
                continue;
            }

            var address = asset.ContractAddress!;
            if (catalogTokens.TryGetValue(address, out var token))
            {
                tokens.Add(new SweepCoinTokenMeta(
                    address, token.SvgIcon, token.Code));
                decimalsByAsset.Add(asset.Key, token.Divisibility);
            }
            else
            {
                tokens.Add(new SweepCoinTokenMeta(
                    address,
                    FungibleTokenSvg.DefaultIcon,
                    address));
                decimalsByAsset.Add(asset.Key, 0);
            }
        }

        var indexes = new List<long>();
        var refs = new List<IReadOnlyList<int>>();
        var addresses = new List<SweepCoinAddressMeta>();
        foreach (var vaultRows in rows.GroupBy(row => row.VaultId))
        {
            var first = vaultRows.First();
            var balances = new Dictionary<string, double>(StringComparer.Ordinal);
            var tokenRefs = new List<int>();
            foreach (var row in vaultRows)
            {
                var asset = AssetId.FromKey(row.Asset, family.Addresses);
                var tokenIndex = tokenIndexes[asset.Key];
                var token = tokens[tokenIndex];
                var decimals = decimalsByAsset[asset.Key];
                balances.Add(token.Code, (double)row.Balance / Math.Pow(10, decimals));
                tokenRefs.Add(tokenIndex);
            }

            indexes.Add(first.Index);
            refs.Add(tokenRefs);
            addresses.Add(new SweepCoinAddressMeta(
                first.Address, balances));
        }

        return Json(new SweepCoinsMetaResponse(indexes, tokens, refs, addresses, requestToken));
    }

    [HttpPost("mark-swept")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkSwept(
        string chainKey,
        [FromBody] MarkSweptRequest request,
        CancellationToken cancellationToken)
    {
        var store = HttpContext.GetStoreData();
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        if (request is null ||
            request.Indexes is null ||
            request.Tokens is null ||
            request.Refs is null ||
            request.Indexes.Count == 0 ||
            request.Refs.Count != request.Indexes.Count ||
            request.Indexes.Any(index => index < 0))
            return BadRequest("The sweep details are invalid.");

        var family = chainFamilies.Get(chain);
        var assets = new List<AssetId>(request.Tokens.Count);
        foreach (var token in request.Tokens)
        {
            if (!family.Addresses.TryParse(token, out var canonicalToken, out _))
                return BadRequest("A swept token address is invalid.");

            assets.Add(family.Addresses.IsZero(canonicalToken)
                ? AssetId.Native
                : AssetId.FungibleToken(canonicalToken, family.Addresses));
        }

        if (assets.Select(asset => asset.Key).Distinct(StringComparer.Ordinal).Count() != assets.Count)
            return BadRequest("The token list contains duplicate addresses.");

        var requestedPairs = new HashSet<(long Index, string Asset)>();
        for (var i = 0; i < request.Indexes.Count; i++)
        {
            var refs = request.Refs[i];
            if (refs is null || refs.Count == 0 || refs.Any(tokenIndex =>
                    tokenIndex < 0 || tokenIndex >= assets.Count) ||
                refs.Distinct().Count() != refs.Count)
                return BadRequest("The sweep references are invalid.");

            foreach (var tokenIndex in refs)
                if (!requestedPairs.Add((request.Indexes[i], assets[tokenIndex].Key)))
                    return BadRequest("The sweep details contain duplicate index-token pairs.");
        }

        if (requestedPairs.Count == 0)
            return BadRequest("No vault assets were selected for sweeping.");

        var context = await chainSettings.GetContext(store.Id, chain.Key);
        if (context is null)
            return Problem(
                detail: "The chain is not configured for this store.",
                statusCode: StatusCodes.Status503ServiceUnavailable);

        var indexes = request.Indexes.Distinct().ToArray();
        var assetKeys = requestedPairs.Select(pair => pair.Asset).Distinct(StringComparer.Ordinal).ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.VaultAssets
            .Include(asset => asset.Vault)
            .ThenInclude(vault => vault.Scope)
            .Where(asset =>
                asset.Vault.Scope.StoreId == store.Id &&
                asset.Vault.Scope.ChainKey == chain.Key &&
                asset.Vault.Scope.Active &&
                indexes.Contains(asset.Vault.Idx) &&
                assetKeys.Contains(asset.Asset))
            .ToListAsync(cancellationToken);
        var watches = candidates
            .Where(asset => requestedPairs.Contains((asset.Vault.Idx, asset.Asset)))
            .ToList();
        var watchesByPair = watches.ToDictionary(asset => (asset.Vault.Idx, asset.Asset));
        var client = family.CreateClient(chain, context.RpcUrl, context.RpcHeaders);
        using var endpoint = endpoints.Create(
            context.RpcUrl, chainOptions.Get(chain).MulticallChunkSize, context.RpcHeaders);
        var rpc = endpoint.Rpc;

        if (watchesByPair.Count != requestedPairs.Count)
            return BadRequest("One or more selected vault assets were not found.");

        if (string.IsNullOrWhiteSpace(request.TxHash) || !family.TxHashes.IsValid(request.TxHash))
            return BadRequest("The transaction hash is invalid.");

        var transaction = await rpc.GetTransactionInfo(request.TxHash, cancellationToken);
        if (transaction is null)
            return BadRequest("The transaction is unavailable.");

        if (!sweepTransactionValidator.TryValidate(
                family.Addresses, context.Factory, context.Wallet, transaction, out var sender))
            return BadRequest("The transaction is not a sweep from the configured wallet to the configured factory.");

        if (await db.VaultSweeps.AnyAsync(
                sweep => sweep.ChainKey == chain.Key && sweep.TxHash == transaction.Hash,
                cancellationToken))
            return Conflict("This transaction has already been recorded.");

        var submittedAt = timeProvider.GetUtcNow();
        var sweep = new VaultSweep
        {
            ScopeId = watches[0].Vault.ScopeId,
            ChainKey = chain.Key,
            TxHash = transaction.Hash,
            Sender = sender,
            Status = transaction.BlockNumber is null ? VaultSweepStatus.Submitted : VaultSweepStatus.Confirmed,
            BlockNumber = transaction.BlockNumber,
            BlockHash = transaction.BlockHash,
            SubmittedAt = submittedAt,
            ConfirmedAt = transaction.BlockNumber is null ? null : submittedAt,
            CreatedBy = User.Identity?.Name ?? store.Id,
            Items = requestedPairs.Select(pair =>
            {
                var watch = watchesByPair[pair];
                return new VaultSweepItem
                {
                    VaultId = watch.VaultId,
                    Asset = watch.Asset,
                    ExpectedAmount = watch.LastObservedBalance
                };
            }).ToList()
        };
        db.VaultSweeps.Add(sweep);
        await db.SaveChangesAsync(cancellationToken);

        await client.VerifyNetwork(cancellationToken);
        var head = await client.GetHead(cancellationToken);
        await balanceReconciler.Reconcile(
            client,
            head,
            watches.Select(watch => new WatchWork(watch, null)).ToList(),
            timeProvider.GetUtcNow(),
            cancellationToken);
        return Ok();
    }

    [HttpGet("{**assetPath}")]
    public IActionResult Asset(string chainKey, string? assetPath)
    {
        if (HttpContext.GetStoreData() is null || !TryGetChain(chainKey) ||
            string.IsNullOrEmpty(assetPath) || !IsSafeAssetPath(assetPath))
            return NotFound();

        var asset = Resources.GetFileInfo(assetPath);
        if (!asset.Exists || asset.IsDirectory)
            return NotFound();

        var contentType = ContentTypes.TryGetContentType(asset.Name, out var type)
            ? type
            : "application/octet-stream";
        Response.Headers.CacheControl = "private, max-age=86400";

        if (IsSweepJavaScriptAsset(assetPath))
            return File(GetJavaScriptAssetBytes(assetPath, GetSweepBasePath(assetPath)), contentType);

        if (IsTextContentType(contentType))
        {
            var textAsset = TextAssets.GetOrAdd(assetPath, path =>
            {
                using var reader = new StreamReader(Resources.GetFileInfo(path).CreateReadStream());
                var text = reader.ReadToEnd();
                return new TextAsset(text.Contains(BasePathPlaceholder, StringComparison.Ordinal) ? text : null);
            });
            if (textAsset.Template is { } template)
            {
                var rewritten = RewriteBasePath(template, GetSweepBasePath(assetPath));
                return File(Encoding.UTF8.GetBytes(rewritten), contentType);
            }
        }

        return File(asset.CreateReadStream(), contentType);
    }

    internal static string RewriteBasePath(string text, string basePath) =>
        text.Replace(BasePathPlaceholder, basePath, StringComparison.Ordinal);


    private void AllowUnsafeStyle()
    {
        contentSecurityPolicies.Add("style-src", "'self'");
        contentSecurityPolicies.Add("style-src", "'unsafe-inline'");
        contentSecurityPolicies.Add("style-src-elem", "'self' 'unsafe-inline'");
        contentSecurityPolicies.Add("style-src-attr", "'self' 'unsafe-inline'");
    }

    private void AddScriptHashes(string storeId, string chainKey, string html)
    {
        var hashes = ScriptHashes.GetOrAdd(
            (storeId, chainKey),
            _ => new Lazy<string[]>(
                () => CreateScriptHashes(html),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        foreach (var hash in hashes)
            contentSecurityPolicies.Add("script-src", $"'sha256-{hash}'");
    }

    internal static string[] CreateScriptHashes(string html)
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match scriptTag in ScriptTagRegex.Matches(html))
        {
            if (ScriptSourceAttributeRegex.IsMatch(scriptTag.Groups["attributes"].Value))
                continue;

            var script = scriptTag.Groups["content"].Value.Replace("\r\n", "\n", StringComparison.Ordinal);
            hashes.Add(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script))));
        }

        return hashes.OrderBy(hash => hash, StringComparer.Ordinal).ToArray();
    }

    private static byte[] GetJavaScriptAssetBytes(string path, string basePath)
    {
        var asset = JavaScriptAssets.GetOrAdd(
            path,
            static path => new Lazy<JavaScriptAsset>(
                () => LoadJavaScriptAsset(path),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        return asset.Template is { } template
            ? Encoding.UTF8.GetBytes(RewriteBasePath(template, basePath))
            : asset.Content;
    }

    private static JavaScriptAsset LoadJavaScriptAsset(string path)
    {
        using var stream = Resources.GetFileInfo(path).CreateReadStream();
        using var contentStream = new MemoryStream();
        stream.CopyTo(contentStream);
        var content = contentStream.ToArray();
        using var reader = new StreamReader(new MemoryStream(content));
        var text = reader.ReadToEnd();
        return new JavaScriptAsset(
            content,
            text.Contains(BasePathPlaceholder, StringComparison.Ordinal) ? text : null);
    }

    private static bool IsSweepJavaScriptAsset(string path) =>
        path.StartsWith("_astro/", StringComparison.Ordinal) &&
        Path.GetExtension(path).Equals(".js", StringComparison.OrdinalIgnoreCase);

    private string GetSweepBasePath(string? assetPath = null)
    {
        var path = Request.PathBase.Add(Request.Path).Value!;
        if (assetPath is not null)
            path = path[..^(assetPath.Length + 1)];

        return path.Trim('/');
    }

    private static string GetNativeSvg(string logoDataUri)
    {
        const string svgDataUriPrefix = "data:image/svg+xml,";
        return logoDataUri.StartsWith(svgDataUriPrefix, StringComparison.OrdinalIgnoreCase)
            ? Uri.UnescapeDataString(logoDataUri[svgDataUriPrefix.Length..])
            : logoDataUri;
    }

    private static bool IsTextContentType(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("xml", StringComparison.OrdinalIgnoreCase);

    private sealed record CoinBalanceRow(
        long VaultId,
        long Index,
        string Address,
        string Asset,
        BigInteger Balance);

    private sealed record JavaScriptAsset(byte[] Content, string? Template);

    private sealed record TextAsset(string? Template);

    private bool TryGetChain(string key) => TryGetChain(key, out _);

    private bool TryGetChain(string key, out ChainDescriptor chain)
    {
        try
        {
            chain = chains.Get(new ChainKey(key));
            return true;
        }
        catch (ArgumentException)
        {
            chain = null!;
            return false;
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            chain = null!;
            return false;
        }
    }

    private static bool IsSafeAssetPath(string path) =>
        !path.StartsWith("/", StringComparison.Ordinal) &&
        !path.Contains('\\') &&
        !path.Contains(':') &&
        path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");
}

/// <summary>Metadata required to connect the sweep UI to a configured chain.</summary>
public sealed record SweepChainMetaResponse(
    ulong Id,
    string Name,
    string ChainFamily,
    string RpcUrl,
    string Factory,
    string InitCodeHash,
    string CurrentWallet,
    SweepNativeAssetMeta NativeAsset);

/// <summary>Native-asset display information for the sweep UI.</summary>
public sealed record SweepNativeAssetMeta(string IconSvg, string Code, int Decimals);

/// <summary>A fungible or native asset available to sweep.</summary>
public sealed record SweepCoinTokenMeta(string Address, string IconSvg, string Code);

/// <summary>Balances observed at one vault address.</summary>
public sealed record SweepCoinAddressMeta(string Address, IReadOnlyDictionary<string, double> Balances);

/// <summary>Non-zero, observed balances and their vault-index token references.</summary>
public sealed record SweepCoinsMetaResponse(
    IReadOnlyList<long> Indexes,
    IReadOnlyList<SweepCoinTokenMeta> Tokens,
    IReadOnlyList<IReadOnlyList<int>> Refs,
    IReadOnlyList<SweepCoinAddressMeta> Addresses,
    string Rvt);

/// <summary>Vault assets and transaction hash reported as swept by the sweep interface.</summary>
public sealed record MarkSweptRequest(
    IReadOnlyList<long> Indexes,
    IReadOnlyList<string> Tokens,
    IReadOnlyList<IReadOnlyList<int>> Refs,
    string TxHash);
