using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Glacier.Agent.Llm;

/// <summary>
/// Shared HTTP client factory for Glacier.Agent that delegates public requests to the system/environment proxy
/// while bypassing proxy servers for loopback, mDNS (.local), and private RFC1918 / link-local / ULA LAN hosts.
/// </summary>
internal static class GlacierAgentHttpClientFactory
{
    public static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new LocalBypassWebProxy()
        };
    }

    public static HttpClient CreateClient(TimeSpan? timeout = null)
    {
        var client = new HttpClient(CreateHandler());
        if (timeout.HasValue)
        {
            client.Timeout = timeout.Value;
        }
        return client;
    }

    public static bool IsBypassedUri(Uri? uri)
    {
        if (uri is null)
            return false;

        if (uri.IsLoopback)
            return true;

        string host = (uri.Host ?? string.Empty).Trim();
        if (host.Length == 0)
            return false;

        if (host.StartsWith('[') && host.EndsWith(']') && host.Length >= 2)
        {
            host = host[1..^1];
        }

        int zoneIdx = host.IndexOf('%');
        if (zoneIdx >= 0)
        {
            host = host[..zoneIdx];
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out IPAddress? ip))
            return false;

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!ip.TryWriteBytes(bytes, out int written) || written != 4)
                return false;

            return bytes[0] == 127 ||
                   bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   bytes[0] == 0;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Loopback) || ip.Equals(IPAddress.IPv6Any))
                return true;

            Span<byte> bytes = stackalloc byte[16];
            if (!ip.TryWriteBytes(bytes, out int written) || written != 16)
                return false;

            bool isUla = (bytes[0] & 0xFE) == 0xFC;
            bool isLinkLocal = bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80;
            return isUla || isLinkLocal;
        }

        return false;
    }

    private sealed class LocalBypassWebProxy : IWebProxy
    {
        private readonly IWebProxy _systemProxy = HttpClient.DefaultProxy;

        public ICredentials? Credentials
        {
            get => _systemProxy.Credentials;
            set => _systemProxy.Credentials = value;
        }

        public Uri? GetProxy(Uri destination)
            => IsBypassed(destination) ? null : _systemProxy.GetProxy(destination);

        public bool IsBypassed(Uri host)
            => IsBypassedUri(host) || _systemProxy.IsBypassed(host);
    }
}
