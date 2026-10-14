using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// Network diagnostics and one safe change. Reads: adapters, addresses, gateway, DNS servers, reachability, ping and a DNS lookup of
/// one name. Change: reconnect the current Wi-Fi network. It never reads a Wi-Fi password or a VPN secret, changes no firewall, proxy
/// or route, scans no range or port, and captures no traffic: the only external programs are fixed netsh templates.
/// </summary>
public sealed partial class NetworkBackend(ControlRefs refs, IControlProcessRunner runner) : IControlBackend
{
    private const string Netsh = "netsh";

    public ControlDomain Domain => ControlDomain.Network;

    [GeneratedRegex(@"^(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.)*[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex HostPattern();

    // Digits, dots and dashes only: an address, a range ("192.168.1.1-254") or a malformed address, never a name to look up.
    [GeneratedRegex(@"^[0-9.\-]+$")]
    private static partial Regex NumericOnly();

    [GeneratedRegex(@"^[\p{L}\p{N} ._\-]{1,32}$")]
    private static partial Regex ProfilePattern();

    /// <summary>One plain host name or one address: no scheme, path, port, range or list.</summary>
    public static bool IsPlainHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            return !address.Equals(IPAddress.Broadcast) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
                   && !(address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv6Multicast)
                   && !(address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224);
        }

        return !NumericOnly().IsMatch(host) && HostPattern().IsMatch(host);
    }

    public async Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        switch (view)
        {
            case "adapters":
                return ControlRead.Ok(new { adapters = Adapters() });
            case "status":
                {
                    var adapters = Adapters();
                    var (internet, ssid, bars) = Connection();
                    return await Task.FromResult(ControlRead.Ok(new
                    {
                        online = NetworkInterface.GetIsNetworkAvailable(),
                        internet,
                        connectedAdapters = adapters.Count(a => a.Status == "up"),
                        wifi = new { connected = ssid is not null, network = ssid, signalBars = ssid is not null ? bars : null },
                        adapters = adapters.Where(a => a.Status == "up" || a.Kind != "other").ToList(),
                    }));
                }

            case "ping":
                return await PingAsync(args.ElementAtOrDefault(0), cancellationToken);
            case "dns":
                return await DnsAsync(args.ElementAtOrDefault(0), cancellationToken);
            case "reach":
                return await ReachAsync(args.ElementAtOrDefault(0), cancellationToken);
            default:
                return ControlRead.Fail("Unknown network view.");
        }
    }

    private List<AdapterInfo> Adapters()
    {
        var list = new List<AdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties? properties = null;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
            }

            var ipv4 = properties?.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
            var gateway = properties?.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
            var dns = properties?.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).Take(3).ToArray() ?? [];
            var kind = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "wifi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "ethernet",
                _ => "other",
            };
            list.Add(new AdapterInfo(
                refs.Issue("n", nic.Id), nic.Name, kind, nic.OperationalStatus == OperationalStatus.Up ? "up" : "down", ipv4, gateway, dns,
                nic.OperationalStatus == OperationalStatus.Up && nic.Speed > 0 ? (int)(nic.Speed / 1_000_000) : null));
        }

        return list;
    }

    private sealed record AdapterInfo(string Id, string Name, string Kind, string Status, string? Ipv4, string? Gateway, string[] Dns, int? SpeedMbps);

    private async Task<ControlRead> PingAsync(string? host, CancellationToken cancellationToken)
    {
        if (!IsPlainHost(host))
        {
            return ControlRead.Fail("Give one plain host name or address to ping.");
        }

        try
        {
            using var ping = new Ping();
            var times = new List<long>();
            var lost = 0;
            string? address = null;
            for (var i = 0; i < 4; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reply = await ping.SendPingAsync(host!, 2_000);
                if (reply.Status == IPStatus.Success)
                {
                    times.Add(reply.RoundtripTime);
                    address ??= reply.Address?.ToString();
                }
                else
                {
                    lost++;
                }
            }

            return ControlRead.Ok(new
            {
                host,
                address,
                sent = 4,
                received = times.Count,
                lost,
                minMs = times.Count > 0 ? times.Min() : (long?)null,
                avgMs = times.Count > 0 ? (long)times.Average() : (long?)null,
                maxMs = times.Count > 0 ? times.Max() : (long?)null,
            });
        }
        catch (Exception failure) when (failure is PingException or SocketException or InvalidOperationException)
        {
            return ControlRead.Ok(new { host, sent = 4, received = 0, lost = 4, note = "The name could not be resolved or the host is unreachable." });
        }
    }

    private static async Task<ControlRead> DnsAsync(string? host, CancellationToken cancellationToken)
    {
        if (!IsPlainHost(host) || IPAddress.TryParse(host, out _))
        {
            return ControlRead.Fail("Give one host name to look up.");
        }

        var clock = Stopwatch.StartNew();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            var addresses = await Dns.GetHostAddressesAsync(host!, limit.Token);
            return ControlRead.Ok(new { host, resolved = addresses.Length > 0, addresses = addresses.Select(a => a.ToString()).Take(6).ToArray(), ms = clock.ElapsedMilliseconds });
        }
        catch (SocketException)
        {
            return ControlRead.Ok(new { host, resolved = false, addresses = Array.Empty<string>(), ms = clock.ElapsedMilliseconds });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ControlRead.Ok(new { host, resolved = false, addresses = Array.Empty<string>(), ms = clock.ElapsedMilliseconds, note = "The lookup timed out." });
        }
    }

    private static async Task<ControlRead> ReachAsync(string? target, CancellationToken cancellationToken)
    {
        if (!ControlPolicy.IsAllowedUrl(target, out var url))
        {
            return ControlRead.Fail("Give one http or https address.");
        }

        var clock = Stopwatch.StartNew();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 4, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(8) };
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return ControlRead.Ok(new { reachable = true, status = (int)response.StatusCode, ms = clock.ElapsedMilliseconds, host = new Uri(url).Host });
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return ControlRead.Ok(new { reachable = false, ms = clock.ElapsedMilliseconds, host = new Uri(url).Host });
        }
    }

    /// <summary>The current connection from Windows' own connectivity profile: fast, no program started.</summary>
    private static (bool Internet, string? Ssid, int? Bars) Connection()
    {
        try
        {
            var profile = global::Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
            {
                return (false, null, null);
            }

            var internet = profile.GetNetworkConnectivityLevel() == global::Windows.Networking.Connectivity.NetworkConnectivityLevel.InternetAccess;
            var ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
            return (internet, string.IsNullOrWhiteSpace(ssid) ? null : ssid, profile.GetSignalBars());
        }
        catch (Exception failure) when (failure is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return (false, null, null);
        }
    }

    private async Task<(bool Connected, string? Ssid, string? Signal)> WifiAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await runner.RunAsync(Netsh, ["wlan", "show", "interfaces"], TimeSpan.FromSeconds(6), cancellationToken);
            if (result.ExitCode != 0)
            {
                return (false, null, null);
            }

            string? Field(string name) => result.Output.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith(name, StringComparison.OrdinalIgnoreCase) && l.Contains(':'))
                .Select(l => l[(l.IndexOf(':') + 1)..].Trim())
                .FirstOrDefault();

            var state = Field("State");
            var ssid = Field("SSID");
            return (state is not null && state.Equals("connected", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(ssid), ssid, Field("Signal"));
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, null, null);
        }
    }

    public async Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        if (action.Key != "network.reconnect_wifi")
        {
            return ControlResult.Fail("Unsupported network action.");
        }

        var wifi = await WifiAsync(cancellationToken);
        if (!wifi.Connected || wifi.Ssid is null)
        {
            return ControlResult.Fail("Wi-Fi isn't connected, so there is nothing to reconnect.");
        }

        if (!ProfilePattern().IsMatch(wifi.Ssid))
        {
            return ControlResult.Fail("This Wi-Fi network name can't be reconnected from here.");
        }

        var disconnected = await runner.RunAsync(Netsh, ["wlan", "disconnect"], TimeSpan.FromSeconds(10), cancellationToken);
        if (disconnected.ExitCode != 0)
        {
            return ControlResult.Fail("Windows refused to disconnect Wi-Fi. Nothing was changed.");
        }

        await Task.Delay(1_000, cancellationToken);
        await runner.RunAsync(Netsh, ["wlan", "connect", "name=" + wifi.Ssid], TimeSpan.FromSeconds(15), cancellationToken);
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await Task.Delay(1_000, cancellationToken);
            if ((await WifiAsync(cancellationToken)).Connected)
            {
                return ControlResult.Ok("Wi-Fi reconnected.");
            }
        }

        return ControlResult.Maybe("Wi-Fi was disconnected and did not come back yet.");
    }
}
