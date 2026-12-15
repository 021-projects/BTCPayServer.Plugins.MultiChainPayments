// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Linq;
using System.Net.Http;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments;

public class MultiChainPaymentsPlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.4.5" }
    };

    public override void Execute(IServiceCollection services)
    {
        var configuration = ((PluginServiceCollection)services).BootstrapServices.GetRequiredService<IConfiguration>();
        var options = MultiChainPaymentsOptions.From(configuration);
        var chainRegistry = ChainRegistry.From(configuration);
        var chainOptions = chainRegistry.Chains.Select(chain => ChainOptions.From(configuration, chain)).ToArray();
        var logger = ((PluginServiceCollection)services).BootstrapServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger<MultiChainPaymentsPlugin>();
        foreach (var chainOption in chainOptions)
            if (!chainOption.Deployment.TryValidate(
                    ChainAddressCodecs.Get(chainOption.Chain.Family), out var deploymentError))
                logger.LogError("{Chain} MultiChainPayments deployment is not configured: {Reason}",
                    chainOption.Chain.DisplayName, deploymentError);

        // MCPL-AD-COMPONENT-BEGIN
        services.AddSingleton(options);
        services.AddHttpClient("MultiChainPaymentsSponsorApi");
        services.AddSingleton<ISponsorApiClient>(provider =>
            new SponsorApiClient(
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("MultiChainPaymentsSponsorApi"),
                new Uri("https://mcpay.gnz.is/api")));
        services.AddSingleton<ISponsorInfoService, SponsorInfoService>();
        // MCPL-AD-COMPONENT-END
        
        services.AddSingleton(chainRegistry);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        var chainOptionsRegistry = new ChainOptionsRegistry(chainOptions);
        services.AddSingleton(chainOptionsRegistry);
        services.AddSingleton<IAssetCatalog, BtcPayAssetCatalog>();
        services.AddSingleton<IChainFamily, EvmFamily>();
        services.AddSingleton<IChainFamily, TvmFamily>();
        services.AddSingleton<ChainFamilyRegistry>();

        // Database
        services.AddPluginDbContext<MultiChainPaymentsDbContext>();
        services.AddSingleton<IVaultStore, EfVaultStore>();
        services.AddSingleton<IVaultAssetStore, EfVaultAssetStore>();
        services.AddSingleton<IStoreEndpointStore, EfStoreEndpointStore>();
        services.AddSingleton<IFungibleTokenStore, EfFungibleTokenStore>();

        // RPC layer
        services.AddSingleton(new RpcUrlPolicy(options.AllowLoopbackHttp));
        services.AddSingleton(new EvmRpcOptions { MaxCachedClients = options.MaxRpcGroups });
        services.AddSingleton<IEvmRpcClientFactory, EvmRpcClientFactory>();
        services.AddSingleton<IEvmEndpointFactory, EvmEndpointFactory>();

        // Domain services
        services.AddSingleton<IIndexRecovery, IndexRecovery>();
        services.AddSingleton<IStoreAssetDisabler, StoreAssetDisabler>();
        services.AddSingleton<IAddressAllocator, AddressAllocator>();
        services.AddSingleton<IChainConfigValidator, ChainConfigValidator>();
        services.AddSingleton<ISweepTransactionValidator, SweepTransactionValidator>();
        services.AddSingleton<IChainStoreSettings, ChainStoreSettings>();

        // Tracking
        services.AddSingleton<IInvoiceGateway, BtcPayInvoiceGateway>();
        services.AddSingleton<IBalanceReconciler, BalanceReconciler>();
        services.AddSingleton<WatchMaintenance>();
        services.AddSingleton<WatchGroupLoop>();
        services.AddSingleton<ChainWatchStatus>();
        services.AddHostedService<FactoryRecoveryStartupService>();
        services.AddHostedService<WatchHost>();
        services.AddHostedService<StoreRemovedHostedService>();
        services.AddSingleton<ISyncSummaryProvider, ChainSyncSummaryProvider>();
        
        // Payment method
        PaymentMethodRegistrar.Register(services, chainRegistry);

        // UI
        services.AddUIExtension("store-wallets-nav", "MultiChainPayments/StoreWalletsNav");
        services.AddUIExtension("server-nav", "MultiChainPayments/FungibleTokenServerNavExtension");
        services.AddUIExtension("store-invoices-payments", "MultiChainPayments/ViewPaymentData");
        services.AddUIExtension("checkout-payment-method", "MultiChainPayments/AssetPicker");
        services.AddUIExtension("checkout-end", "MultiChainPayments/AssetPickerScript");
    }
}
