// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class ConfigValidationResult
{
    /// <summary>Field name (matching the config property) to message.</summary>
    public List<(string Field, string Message)> Errors { get; } = [];

    public List<string> Warnings { get; } = [];
    public ChainPaymentMethodConfig? Config { get; set; }
    public string? Factory { get; set; }
    public bool WalletChanged { get; set; }
    public ParsedRpcHeaders RpcHeaders { get; set; } = new("", Array.Empty<KeyValuePair<string, string>>());
    public bool IsValid => Errors.Count == 0;
    public void Error(string field, string message) => Errors.Add((field, message));
}

public interface IChainConfigValidator
{
    Task<ConfigValidationResult> Validate(
        ChainDescriptor chain,
        string storeId,
        ChainPaymentMethodConfig input,
        ChainPaymentMethodConfig? previous,
        string? rpcHeaders = null,
        CancellationToken ct = default);
}

/// <summary>Server-side validation shared by the settings controller and payment method validation.</summary>
public sealed class ChainConfigValidator(
    ChainFamilyRegistry families,
    RpcUrlPolicy urlPolicy,
    ChainOptionsRegistry chainOptionsByChain) : IChainConfigValidator
{
    public async Task<ConfigValidationResult> Validate(
        ChainDescriptor chain,
        string storeId,
        ChainPaymentMethodConfig input,
        ChainPaymentMethodConfig? previous,
        string? rpcHeaders = null,
        CancellationToken ct = default)
    {
        var result = new ConfigValidationResult();

        var family = families.Get(chain);
        var optionsForChain = chainOptionsByChain.Get(chain);
        var addressCodec = family.Addresses;
        if (!optionsForChain.Deployment.TryValidateFactory(addressCodec, out var factoryDeploymentError))
            result.Error(string.Empty, factoryDeploymentError);
        if (!optionsForChain.Deployment.TryValidateInitCodeHash(out var initCodeHashError))
            result.Error(string.Empty, initCodeHashError);

        if (input.RequiredConfirmations is < 0)
            result.Error(nameof(input.RequiredConfirmations), "Required confirmations must be at least 0.");

        if (RpcHeaderParser.TryParse(rpcHeaders, out var parsedHeaders, out var headerError))
            result.RpcHeaders = parsedHeaders;
        else
            result.Error("RpcHeaders", headerError!);

        // Wallet
        string? wallet = null;
        if (!addressCodec.TryParseWallet(input.Wallet, out var w, out var walletError))
            result.Error(nameof(input.Wallet), walletError!);
        else
            wallet = w;

        var previousWallet = previous?.Wallet;
        var walletChanged = wallet is not null && !string.Equals(wallet, previousWallet, StringComparison.Ordinal);
        result.WalletChanged = walletChanged;

        // The server deployment is authoritative; changing it switches this store on its next save.
        var factory = optionsForChain.Deployment.Factory;
        if (string.IsNullOrEmpty(factory))
            result.Error(string.Empty, "The MultiChainPayments factory address is not configured on this server.");
        else if (!addressCodec.TryParse(factory, out factory, out var factoryError) || addressCodec.IsZero(factory))
            result.Error(string.Empty, factoryError ?? "Invalid factory address.");

        var rpcUrlUnchanged = !string.IsNullOrWhiteSpace(previous?.RpcUrl) &&
                              string.Equals(input.RpcUrl, previous.RpcUrl, StringComparison.Ordinal);

        // RPC URL: a new one, or keep the stored one
        Uri? rpcUrl = null;
        if (rpcUrlUnchanged)
        {
            Uri.TryCreate(previous!.RpcUrl, UriKind.Absolute, out rpcUrl);
        }
        else if (!string.IsNullOrWhiteSpace(input.RpcUrl))
        {
            if (!urlPolicy.TryValidate(input.RpcUrl, out var parsed, out var urlError))
                result.Error(nameof(input.RpcUrl), urlError!);
            else
            {
                try
                {
                    if (!await urlPolicy.ValidateResolvedAsync(parsed, ct))
                        result.Error(nameof(input.RpcUrl), "RPC host resolves to a private, local or otherwise disallowed address.");
                    else
                        rpcUrl = parsed;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    result.Error(nameof(input.RpcUrl), "RPC validation timed out.");
                }
            }
        }
        else
        {
            result.Error(nameof(input.RpcUrl), "RPC provider URL is required.");
        }

        if (result.Errors.Any(error => error.Field != nameof(input.RpcUrl)) ||
            wallet is null || factory is null)
            return result;

        result.Config = new ChainPaymentMethodConfig
        {
            Wallet = wallet,
            NetworkId = chain.NetworkId,
            RpcUrl = rpcUrlUnchanged ? previous!.RpcUrl : rpcUrl?.ToString() ?? previous?.RpcUrl,
            RequiredConfirmations = input.RequiredConfirmations ?? chain.Timing.DefaultConfirmations
        };
        result.Factory = factory;

        if (rpcUrl is null || rpcUrlUnchanged)
            return result;

        // Chain checks through the RPC. Failures are reported as validation errors, never thrown.
        try
        {
            if (chain.NetworkId == 0)
                result.Error(nameof(input.RpcUrl), "The configured chain ID is invalid.");
            else
            {
                var client = family.CreateClient(chain, rpcUrl, result.RpcHeaders.Headers);
                await client.VerifyNetwork(ct);
                var factoryKind = (await client.GetAccountKinds([factory], ct))[0];
                if (result.IsValid && factoryKind == AccountKind.Eoa)
                    result.Error(string.Empty, "No factory contract exists at the configured address on this chain.");

                if (result.IsValid)
                {
                    switch ((await client.GetAccountKinds([wallet], ct))[0])
                    {
                        case AccountKind.Contract:
                            result.Error(nameof(input.Wallet), "The wallet is a smart contract. Use an externally owned account that can sign the withdrawal transaction.");
                            break;
                        case AccountKind.Delegated:
                            result.Warnings.Add("This wallet uses EIP-7702 delegation. Make sure the delegate can still send the withdrawal transaction.");
                            break;
                    }
                }
            }
        }
        catch (ChainRpcException e)
        {
            result.Error(nameof(input.RpcUrl), $"RPC check failed: {e.Message}");
        }
        catch (NotSupportedException e)
        {
            result.Error(nameof(input.RpcUrl), e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Error(nameof(input.RpcUrl), "RPC validation timed out.");
        }

        return result;
    }
}
