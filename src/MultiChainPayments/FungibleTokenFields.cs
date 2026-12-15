// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

namespace BTCPayServer.Plugins.MultiChainPayments;

public interface IFungibleTokenFields
{
    string Name { get; set; }
    string Code { get; set; }
    string Symbol { get; set; }
    string SvgIcon { get; set; }
    string? DefaultRateRule { get; set; }
    bool PollEveryBlock { get; set; }
}

public static class FungibleTokenFields
{
    public static T CopyTo<T>(this IFungibleTokenFields source, T destination)
        where T : IFungibleTokenFields
    {
        destination.Name = source.Name;
        destination.Code = source.Code;
        destination.Symbol = source.Symbol;
        destination.SvgIcon = source.SvgIcon;
        destination.DefaultRateRule = source.DefaultRateRule;
        destination.PollEveryBlock = source.PollEveryBlock;
        return destination;
    }
}
