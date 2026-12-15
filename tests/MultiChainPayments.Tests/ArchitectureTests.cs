using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ArchitectureTests
{
    [Fact]
    public void DataLayerDoesNotDependOnBtcpayServicesPaymentsOrNethereum()
    {
        var dataDirectory = Path.Combine(FindRepositoryRoot(), "src", "MultiChainPayments", "Data");
        var sources = Directory.GetFiles(dataDirectory, "*.cs", SearchOption.AllDirectories);

        Assert.NotEmpty(sources);
        foreach (var source in sources)
        {
            var text = File.ReadAllText(source);
            Assert.DoesNotContain("BTCPayServer.Services", text, StringComparison.Ordinal);
            Assert.DoesNotContain("BTCPayServer.Payments", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Nethereum.", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ChainScopedStoreInterfaceMethodsRequireAChainKey()
    {
        var storeInterfaces = new[]
        {
            typeof(IVaultStore),
            typeof(IVaultAssetStore),
            typeof(IStoreEndpointStore)
        };

        foreach (var storeInterface in storeInterfaces)
        foreach (var method in storeInterface.GetMethods())
        {
            if (method.Name == nameof(IVaultStore.DeleteStoreData))
                continue;

            var parameters = method.GetParameters();
            var isStoreScoped = parameters.Any(parameter =>
                parameter.Name is "storeId" or "invoiceId");
            if (isStoreScoped)
                Assert.Contains(parameters, parameter => parameter.ParameterType == typeof(ChainKey));
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "MultiChainPayments")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the MultiChainPayments source tree.");
    }
}
