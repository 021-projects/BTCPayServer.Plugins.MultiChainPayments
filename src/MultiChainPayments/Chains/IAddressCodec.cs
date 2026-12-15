// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public enum AccountKind
{
    Eoa,
    Delegated,
    Contract
}

public interface IAddressCodec
{
    bool TryParse(string? input, out string canonical, out string? error);
    bool TryParseWallet(string? input, out string canonical, out string? error);
    bool IsZero(string canonical);
    AccountKind ClassifyCode(string? code);
    bool HasCode(string? code);
    string ZeroAddress { get; }
}

public interface IHexAddressCodec : IAddressCodec
{
    string ToHex(string address);
    string FromHex(string hex);
}
