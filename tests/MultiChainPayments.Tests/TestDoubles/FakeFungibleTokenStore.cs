using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Data;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class FakeFungibleTokenStore(IEnumerable<FungibleToken>? tokens = null) : IFungibleTokenStore
{
    public List<FungibleToken> Tokens { get; private set; } = tokens?.ToList() ?? [];
    public int Replacements { get; private set; }

    public Task<IReadOnlyList<FungibleToken>> GetAll() =>
        Task.FromResult<IReadOnlyList<FungibleToken>>(Tokens);

    public Task ReplaceAll(IReadOnlyCollection<FungibleToken> tokens)
    {
        Tokens = tokens.ToList();
        Replacements++;
        return Task.CompletedTask;
    }
}
