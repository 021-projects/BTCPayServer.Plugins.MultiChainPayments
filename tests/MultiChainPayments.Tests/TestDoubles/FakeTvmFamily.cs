using System.Security.Cryptography;
using System.Text;
using System.Collections.Generic;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class FakeTvmFamily : IChainFamily
{
    public static readonly string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private readonly ChainSimulator _client;

    public FakeTvmFamily(ChainSimulator? client = null)
    {
        _client = client ?? new ChainSimulator();
        _client.AddressCodec = Addresses;
    }

    public ChainFamily Family => ChainFamily.Tvm;
    public IAddressCodec Addresses { get; } = new TvmAddressCodec();
    public IVaultAddressDeriver Vaults { get; } = new TvmVaultAddressDeriver();
    public IPaymentLinkBuilder Links { get; } = new TvmPaymentLinkBuilder();
    public ITxHashFormat TxHashes { get; } = new TvmTxHashFormat();
    public ChainSimulator Simulator => _client;

    public IChainClient CreateClient(
        ChainDescriptor chain,
        Uri rpcUrl,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
    {
        if (chain.Family != Family)
            throw new ArgumentException($"Chain '{chain.Key}' is not a TVM chain.", nameof(chain));
        return _client;
    }

    private sealed class TvmAddressCodec : IAddressCodec
    {
        public string ZeroAddress => "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb";

        public bool TryParse(string? input, out string canonical, out string? error)
        {
            canonical = input?.Trim() ?? "";
            var valid = canonical.Length == 34 && canonical[0] == 'T' &&
                canonical.Skip(1).All(Base58Alphabet.Contains);
            error = valid ? null : "Address must use the fake TVM base58 format.";
            return valid;
        }

        public bool TryParseWallet(string? input, out string canonical, out string? error)
        {
            if (!TryParse(input, out canonical, out error))
                return false;
            if (!IsZero(canonical))
                return true;
            error = "The zero address cannot be used as a wallet.";
            return false;
        }

        public bool IsZero(string canonical) => canonical == ZeroAddress;
        public AccountKind ClassifyCode(string? code) => string.IsNullOrEmpty(code) ? AccountKind.Eoa : AccountKind.Contract;
        public bool HasCode(string? code) => ClassifyCode(code) != AccountKind.Eoa;
    }

    private sealed class TvmVaultAddressDeriver : IVaultAddressDeriver
    {
        public string Predict(VaultDeployment deployment, string wallet, long index)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            var input = Encoding.UTF8.GetBytes(
                $"{wallet}|{index}|{deployment.Factory}|{deployment.InitCodeHash}");
            var hash = SHA256.HashData(input);
            var number = new System.Numerics.BigInteger(hash, isUnsigned: true, isBigEndian: true);
            var encoded = new StringBuilder();
            while (number > 0)
            {
                number = System.Numerics.BigInteger.DivRem(number, 58, out var remainder);
                encoded.Insert(0, Base58Alphabet[(int)remainder]);
            }
            var body = encoded.ToString();
            body = body.Length > 33 ? body[^33..] : body.PadLeft(33, '1');
            return "T" + body;
        }

        public IReadOnlyList<string> PredictRange(
            VaultDeployment deployment, string wallet, long from, int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            return Enumerable.Range(0, count)
                .Select(offset => Predict(deployment, wallet, checked(from + offset)))
                .ToList();
        }
    }

    private sealed class TvmPaymentLinkBuilder : IPaymentLinkBuilder
    {
        public string? Build(
            ChainDescriptor chain, AssetDescriptor asset, string? destination, ulong? networkId,
            System.Numerics.BigInteger due) =>
            string.IsNullOrEmpty(destination) ? null : $"tvm:{networkId ?? chain.NetworkId}/{destination}?amount={due}";
    }

    private sealed class TvmTxHashFormat : ITxHashFormat
    {
        public bool IsValid(string transactionHash) =>
            transactionHash.StartsWith("TX", StringComparison.Ordinal) &&
            transactionHash.Length == 66 && transactionHash[2..].All(Uri.IsHexDigit);
    }
}
