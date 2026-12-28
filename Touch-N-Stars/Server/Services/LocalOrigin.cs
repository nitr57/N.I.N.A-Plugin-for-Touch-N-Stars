#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace TouchNStars.Server.Services;

/// <summary>
/// Tells the app from a foreign web page by the Origin header a browser sends. The API allows every origin (CORS *), so any
/// page the user has open could otherwise change settings on a PINS in the same network.
/// </summary>
public static class LocalOrigin {
    private static readonly string[] AppSchemes = ["capacitor", "ionic"];

    // Names only a local resolver answers. fritz.box belongs to the maker of the router.
    private static readonly string[] LocalSuffixes = [".local", ".lan", ".home", ".internal", ".localdomain", ".home.arpa", ".fritz.box"];

    /// <summary>True without an origin (no browser), for the installed app, and for a page served in the local network.</summary>
    public static bool IsAllowed(string? origin) {
        if (string.IsNullOrWhiteSpace(origin)) {
            return true;
        }
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) {
            return false;
        }
        string host = uri.DnsSafeHost.ToLowerInvariant();
        if (AppSchemes.Contains(uri.Scheme)) {
            return host == "localhost";
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) {
            return false;
        }
        return IPAddress.TryParse(host, out var address)
            ? IsLocal(address)
            : !host.Contains('.') || LocalSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static bool IsLocal(IPAddress address) {
        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address)) {
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6) {
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        }
        byte[] b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and < 32)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            // Tailscale and other carrier-grade NAT
            || (b[0] == 100 && b[1] is >= 64 and < 128);
    }
}
