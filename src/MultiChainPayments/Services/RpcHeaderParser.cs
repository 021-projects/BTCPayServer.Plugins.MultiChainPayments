// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed record ParsedRpcHeaders(
    string Text,
    IReadOnlyList<KeyValuePair<string, string>> Headers);

public static class RpcHeaderParser
{
    public static bool TryParse(string? text, out ParsedRpcHeaders parsed, out string? error)
    {
        var headers = new List<KeyValuePair<string, string>>();
        var lines = (text ?? "").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var separator = line.IndexOf(':');
            if (separator <= 0)
                return Invalid(index + 1, out parsed, out error);

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (!IsValidName(name) || !IsValidValue(value))
                return Invalid(index + 1, out parsed, out error);

            using var request = new HttpRequestMessage();
            if (!request.Headers.TryAddWithoutValidation(name, value))
                return Invalid(index + 1, out parsed, out error);

            headers.Add(new KeyValuePair<string, string>(name, value));
        }

        parsed = new ParsedRpcHeaders(
            string.Join("\n", headers.Select(header => $"{header.Key}: {header.Value}")),
            headers);
        error = null;
        return true;
    }

    public static string Fingerprint(IReadOnlyList<KeyValuePair<string, string>>? headers)
    {
        if (headers is null || headers.Count == 0)
            return "";

        var value = string.Join("\n", headers.Select(header =>
            $"{header.Key.ToLowerInvariant()}:{header.Value}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static bool IsValidName(string name)
    {
        if (name.Length == 0)
            return false;

        foreach (var character in name)
        {
            if (character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' ||
                character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or
                    '^' or '_' or '`' or '|' or '~')
                continue;
            return false;
        }

        return true;
    }

    private static bool IsValidValue(string value) =>
        value.All(character => character == '\t' || character >= ' ' && character != '\u007f');

    private static bool Invalid(int line, out ParsedRpcHeaders parsed, out string? error)
    {
        parsed = new ParsedRpcHeaders("", Array.Empty<KeyValuePair<string, string>>());
        error = $"RPC header on line {line} is invalid. Use a valid HTTP header name and value separated by a colon.";
        return false;
    }
}
