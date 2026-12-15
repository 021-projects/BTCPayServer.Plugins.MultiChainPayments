// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Net.Http;
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

/// <summary>
/// SSRF defence for the merchant-supplied RPC URL: https only, no credentials in the URL, and no
/// private, link-local, loopback or metadata destinations — checked syntactically, after DNS resolution and
/// again at connect time (see <see cref="ConnectGuardedAsync"/>).
/// </summary>
public sealed class RpcUrlPolicy(bool allowLoopbackHttp = false)
{
    public bool AllowLoopbackHttp { get; } = allowLoopbackHttp;

    public bool TryValidate(string? input, out Uri uri, out string? error)
    {
        uri = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(input) || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "RPC URL is not a valid absolute URL.";
            return false;
        }

        uri = parsed;
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "RPC URL must not contain credentials; use a provider API key path instead.";
            return false;
        }

        var host = parsed.DnsSafeHost;
        var isLoopback = IsLoopbackHost(host);
        if (parsed.Scheme == Uri.UriSchemeHttp && !(AllowLoopbackHttp && isLoopback))
        {
            error = AllowLoopbackHttp ? "http is only allowed for loopback addresses." : "RPC URL must use https.";
            return false;
        }

        if (isLoopback)
        {
            if (!AllowLoopbackHttp)
            {
                error = "Loopback RPC addresses are not allowed.";
                return false;
            }

            return true;
        }

        if (IsBlockedHostName(host))
        {
            error = "RPC host is not allowed.";
            return false;
        }

        if (IPAddress.TryParse(host, out var literal) && IsBlocked(literal))
        {
            error = "RPC address is in a private or reserved range.";
            return false;
        }

        return true;
    }

    /// <summary>Resolves the host and rejects it if any address is blocked.</summary>
    public async Task<bool> ValidateResolvedAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.DnsSafeHost;
        if (AllowLoopbackHttp && IsLoopbackHost(host))
            return true;
        try
        {
            var addresses = IPAddress.TryParse(host, out var ip)
                ? [ip]
                : await Dns.GetHostAddressesAsync(host, ct);
            return addresses.Length > 0 && addresses.All(a => !IsBlocked(a));
        }
        catch (Exception e) when (e is SocketException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Connect callback for SocketsHttpHandler: resolves the name itself, validates every address and
    /// connects to the validated IP, so DNS rebinding between check and use cannot reach internal hosts.
    /// </summary>
    public async ValueTask<System.IO.Stream> ConnectGuardedAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var allowLoopback = AllowLoopbackHttp && IsLoopbackHost(host);
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || (!allowLoopback && addresses.Any(IsBlocked)))
            throw new HttpRequestException("RPC destination is not allowed.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("172.17.0.1", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(Unmap(ip)));

    private static bool IsBlockedHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".localdomain", StringComparison.OrdinalIgnoreCase) ||
        !host.Contains('.') && !host.Contains(':');

    private static IPAddress Unmap(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public static bool IsBlocked(IPAddress address)
    {
        var ip = Unmap(address);
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None))
            return true;

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0 ||
                   b[0] == 10 ||
                   b[0] >= 224 || // multicast, reserved, broadcast
                   (b[0] == 100 && b[1] is >= 64 and <= 127) || // CGNAT
                   (b[0] == 169 && b[1] == 254) || // link-local, cloud metadata
                   (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                   (b[0] == 192 && b[1] == 0 && b[2] == 2) ||
                   (b[0] == 198 && b[1] is 18 or 19) ||
                   (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                   (b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal)
                return true;
            // NAT64 (64:ff9b::/96) embeds an IPv4 address; evaluate it.
            if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0))
                return IsBlocked(new IPAddress(b[12..16]));
            // 2001:db8::/32 documentation range
            return b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8;
        }

        return true;
    }
}
