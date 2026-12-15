using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using System.Collections.Generic;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class SimulatedEvmFamily(ChainSimulator client) : IChainFamily
{
    public ChainFamily Family => ChainFamily.Evm;
    public IAddressCodec Addresses => EvmAddressCodec.Instance;
    public IVaultAddressDeriver Vaults { get; } = new Create2Deriver(0xff, EvmAddressCodec.Instance);
    public IPaymentLinkBuilder Links => EvmFamily.Eip681LinkBuilder.Instance;
    public ITxHashFormat TxHashes => EvmFamily.EvmTxHashFormat.Instance;
    public IReadOnlyList<KeyValuePair<string, string>>? LastRpcHeaders { get; private set; }

    public IChainClient CreateClient(
        ChainDescriptor chain,
        Uri rpcUrl,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
    {
        if (chain.Family != Family)
            throw new ArgumentException("Only EVM test chains are supported.", nameof(chain));
        LastRpcHeaders = rpcHeaders;
        return client;
    }
}
