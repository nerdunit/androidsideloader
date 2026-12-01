using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace AndroidSideloader.Utilities
{
    // Provides DNS fallback functionality using Cloudflare DNS (1.1.1.1, 1.0.0.1) if system DNS fails to resolve critical hostnames
    // Also provides a proxy for rclone that handles DNS resolution
    public static class DnsHelper
    {
        private static readonly string[] FallbackDnsServers = { "1.1.1.1", "1.0.0.1" };
        private static readonly string[] CriticalHostnames =
        {
            "raw.githubusercontent.com",
            "downloads.rclone.org",
            "github.com"
        };

        private static readonly ConcurrentDictionary<string, IPAddress> _dnsCache =
            new ConcurrentDictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _lock = new object();

        // Local proxy for rclone
        private static TcpListener _proxyListener;
        private static CancellationTokenSource _proxyCts;
        private static int _proxyPort;
        private static bool _initialized;
        private static bool _proxyRunning;

        public static bool UseFallbackDns { get; private set; }

        // Gets the proxy URL for rclone to use, or empty string if not needed
        public static string ProxyUrl => _proxyRunning ? $"http://127.0.0.1:{_proxyPort}" : string.Empty;

        // Called after public.json is created/updated to test the hostname
        // Enable fallback DNS if the hostname fails on system DNS but works with fallback DNS
        public static void TestPublicConfigDns()
        {
            TestHostnameDns(GetPublicConfigHostname());
        }

        // Tests a hostname the app is about to use (public mirror, key service).
        // Enables fallback DNS + the local proxy if system DNS fails for it but fallback DNS works.
        public static void TestHostnameDns(string hostname)
        {
            if (string.IsNullOrEmpty(hostname))
                return;

            lock (_lock)
            {
                // If already using fallback, just pre-resolve the new hostname
                if (UseFallbackDns)
                {
                    var ip = ResolveWithFallbackDns(hostname);
                    if (ip != null)
                    {
                        _dnsCache[hostname] = ip;
                        Logger.Log($"Pre-resolved hostname {hostname} -> {ip}");
                    }
                    return;
                }

                // Test if system DNS can resolve the hostname
                bool systemDnsWorks = TestHostnameWithSystemDns(hostname);

                if (!systemDnsWorks)
                {
                    Logger.Log($"System DNS failed for {hostname}. Testing fallback...", LogLevel.WARNING);

                    // Test if fallback DNS works for this hostname
                    var ip = ResolveWithFallbackDns(hostname);
                    if (ip != null)
                    {
                        UseFallbackDns = true;
                        _dnsCache[hostname] = ip;
                        Logger.Log($"Enabled fallback DNS for {hostname} -> {ip}", LogLevel.INFO);
                        ServicePointManager.DnsRefreshTimeout = 0;

                        // Pre-resolve base hostnames too
                        PreResolveHostnames(CriticalHostnames);

                        // Start proxy if not already running
                        if (!_proxyRunning)
                        {
                            StartProxy();
                        }
                    }
                    else
                    {
                        Logger.Log($"Both system and fallback DNS failed for {hostname}", LogLevel.ERROR);
                    }
                }
                else
                {
                    Logger.Log($"System DNS works for hostname: {hostname}");
                }
            }
        }

        private static string GetPublicConfigHostname()
        {
            try
            {
                string configPath = Path.Combine(Environment.CurrentDirectory, "public.json");
                if (!File.Exists(configPath))
                    return null;

                var config = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(configPath));
                if (config != null && config.TryGetValue("baseUri", out string baseUri))
                {
                    return ExtractHostname(baseUri);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to get hostname from public.json: {ex.Message}", LogLevel.WARNING);
            }
            return null;
        }

        private static string[] GetCriticalHostnames()
        {
            var hostnames = new List<string>(CriticalHostnames);

            string host = GetPublicConfigHostname();
            if (!string.IsNullOrWhiteSpace(host) && !hostnames.Contains(host))
            {
                hostnames.Add(host);
                Logger.Log($"Added {host} from public.json to critical hostnames");
            }

            return hostnames.ToArray();
        }

        private static string ExtractHostname(string uriString)
        {
            if (string.IsNullOrWhiteSpace(uriString)) return null;

            if (!uriString.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !uriString.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                uriString = "https://" + uriString;
            }

            if (Uri.TryCreate(uriString, UriKind.Absolute, out Uri uri))
                return uri.Host;

            // Fallback: manual extraction
            string hostname = uriString.Replace("https://", "").Replace("http://", "");
            int idx = hostname.IndexOfAny(new[] { '/', ':' });
            return idx > 0 ? hostname.Substring(0, idx) : hostname;
        }

        public static void Initialize()
        {
            lock (_lock)
            {
                if (_initialized) return;

                Logger.Log("Testing DNS resolution for critical hostnames...");
                var hostnames = GetCriticalHostnames();

                if (TestDns(hostnames, useSystem: true))
                {
                    Logger.Log("System DNS is working correctly.");
                }
                else
                {
                    Logger.Log("System DNS failed. Testing Cloudflare DNS fallback...", LogLevel.WARNING);
                    if (TestDns(hostnames, useSystem: false))
                    {
                        UseFallbackDns = true;
                        Logger.Log("Using Cloudflare DNS fallback.", LogLevel.INFO);
                        PreResolveHostnames(hostnames);
                        ServicePointManager.DnsRefreshTimeout = 0;
                        StartProxy();
                    }
                    else
                    {
                        Logger.Log("Both system and fallback DNS failed.", LogLevel.ERROR);
                    }
                }

                _initialized = true;
            }
        }

        public static void Cleanup() => StopProxy();

        private static bool TestHostnameWithSystemDns(string hostname)
        {
            try
            {
                var addresses = Dns.GetHostAddresses(hostname);
                return addresses?.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool TestDns(string[] hostnames, bool useSystem)
        {
            if (useSystem)
            {
                return hostnames.All(h =>
                {
                    try { return Dns.GetHostAddresses(h)?.Length > 0; }
                    catch { return false; }
                });
            }

            return FallbackDnsServers.Any(server =>
            {
                try { return ResolveWithDns(hostnames[0], server)?.Count > 0; }
                catch { return false; }
            });
        }

        private static void PreResolveHostnames(string[] hostnames)
        {
            foreach (string hostname in hostnames)
            {
                var ip = ResolveWithFallbackDns(hostname);
                if (ip != null)
                {
                    _dnsCache[hostname] = ip;
                    Logger.Log($"Pre-resolved {hostname} -> {ip}");
                }
            }
        }

        private static IPAddress ResolveWithFallbackDns(string hostname)
        {
            foreach (string server in FallbackDnsServers)
            {
                try
                {
                    var addresses = ResolveWithDns(hostname, server);
                    if (addresses?.Count > 0) return addresses[0];
                }
                catch { }
            }
            return null;
        }

        private static List<IPAddress> ResolveWithDns(string hostname, string dnsServer, int timeoutMs = 5000)
        {
            var addresses = new List<IPAddress>();
            hostname = hostname?.Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(hostname) || IPAddress.TryParse(hostname, out _))
                return addresses;

            ushort id = NewTransactionId();
            byte[] query = BuildDnsQuery(hostname, id);

            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                udp.Client.ReceiveTimeout = timeoutMs;
                udp.Client.SendTimeout = timeoutMs;
                // Connected socket: the OS drops datagrams from any other address or port
                udp.Connect(IPAddress.Parse(dnsServer), 53);
                udp.Send(query, query.Length);

                IPEndPoint remoteEp = null;
                foreach (IPAddress ip in ParseDnsResponse(udp.Receive(ref remoteEp), id, hostname))
                {
                    if (IsPublicAddress(ip))
                        addresses.Add(ip);
                    else
                        Logger.Log($"Ignoring non-public fallback DNS answer for {hostname}: {ip}", LogLevel.WARNING);
                }
            }
            return addresses;
        }

        private static ushort NewTransactionId()
        {
            var bytes = new byte[2];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return (ushort)((bytes[0] << 8) | bytes[1]);
        }

        // True if the address is a normal internet address, not loopback, private, link-local or similar
        internal static bool IsPublicAddress(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return false;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;     // this network, private, loopback
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;    // carrier-grade NAT
                if (b[0] == 169 && b[1] == 254) return false;                  // link-local
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;     // private
                if (b[0] == 192 && b[1] == 168) return false;                  // private
                if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;       // IETF protocol assignments
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;   // benchmarking
                if (b[0] >= 224) return false;                                 // multicast, reserved, broadcast
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.Equals(IPAddress.IPv6None) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                    return false;
                byte[] b = ip.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return false;                       // unique local fc00::/7
                return true;
            }

            return false;
        }

        private static byte[] BuildDnsQuery(string hostname, ushort id)
        {
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(IPAddress.HostToNetworkOrder((short)id));
                writer.Write(IPAddress.HostToNetworkOrder((short)0x0100)); // Flags
                writer.Write(IPAddress.HostToNetworkOrder((short)1));      // Questions
                writer.Write(IPAddress.HostToNetworkOrder((short)0));      // Answer RRs
                writer.Write(IPAddress.HostToNetworkOrder((short)0));      // Authority RRs
                writer.Write(IPAddress.HostToNetworkOrder((short)0));      // Additional RRs

                foreach (string label in hostname.Split('.'))
                {
                    writer.Write((byte)label.Length);
                    writer.Write(Encoding.ASCII.GetBytes(label));
                }
                writer.Write((byte)0);
                writer.Write(IPAddress.HostToNetworkOrder((short)1)); // Type A
                writer.Write(IPAddress.HostToNetworkOrder((short)1)); // Class IN

                return ms.ToArray();
            }
        }

        // Parses an A-record answer. Returns nothing unless the reply has our transaction ID,
        // is a response (QR set), has RCODE 0 and repeats exactly the question we asked.
        private static List<IPAddress> ParseDnsResponse(byte[] response, ushort expectedId, string hostname)
        {
            var addresses = new List<IPAddress>();
            if (response == null || response.Length < 12) return addresses;

            ushort id = (ushort)((response[0] << 8) | response[1]);
            if (id != expectedId) return addresses;
            if ((response[2] & 0x80) == 0) return addresses;    // QR: must be a response
            if ((response[2] & 0x02) != 0) return addresses;    // TC: truncated
            if ((response[3] & 0x0F) != 0) return addresses;    // RCODE: must be NOERROR

            int questionCount = (response[4] << 8) | response[5];
            int answerCount = (response[6] << 8) | response[7];
            if (questionCount != 1) return addresses;

            // Question: uncompressed labels that must match the name we asked for
            int pos = 12;
            var labels = new List<string>();
            while (true)
            {
                if (pos >= response.Length) return addresses;
                int len = response[pos];
                if (len == 0) { pos++; break; }
                if ((len & 0xC0) != 0 || pos + 1 + len > response.Length) return addresses;
                labels.Add(Encoding.ASCII.GetString(response, pos + 1, len));
                pos += 1 + len;
            }
            if (!string.Equals(string.Join(".", labels), hostname, StringComparison.OrdinalIgnoreCase)) return addresses;
            if (pos + 4 > response.Length) return addresses;
            ushort qType = (ushort)((response[pos] << 8) | response[pos + 1]);
            ushort qClass = (ushort)((response[pos + 2] << 8) | response[pos + 3]);
            if (qType != 1 || qClass != 1) return addresses;
            pos += 4;

            for (int i = 0; i < answerCount; i++)
            {
                pos = SkipName(response, pos);
                if (pos < 0 || pos + 10 > response.Length) break;

                ushort type = (ushort)((response[pos] << 8) | response[pos + 1]);
                ushort cls = (ushort)((response[pos + 2] << 8) | response[pos + 3]);
                ushort rdLength = (ushort)((response[pos + 8] << 8) | response[pos + 9]);
                pos += 10;

                if (pos + rdLength > response.Length) break;
                if (type == 1 && cls == 1 && rdLength == 4)
                    addresses.Add(new IPAddress(new[] { response[pos], response[pos + 1], response[pos + 2], response[pos + 3] }));
                pos += rdLength;
            }
            return addresses;
        }

        // Returns the position just past a (possibly compressed) name, or -1 if it runs off the end
        private static int SkipName(byte[] data, int pos)
        {
            while (pos < data.Length)
            {
                int len = data[pos];
                if (len == 0) return pos + 1;
                if ((len & 0xC0) == 0xC0) return pos + 2 <= data.Length ? pos + 2 : -1;
                if ((len & 0xC0) != 0) return -1;
                pos += 1 + len;
            }
            return -1;
        }

        public static IPAddress ResolveHostname(string hostname, bool alwaysTryFallback = false)
        {
            if (_dnsCache.TryGetValue(hostname, out IPAddress cached))
                return cached;

            try
            {
                var addresses = Dns.GetHostAddresses(hostname);
                if (addresses?.Length > 0)
                {
                    _dnsCache[hostname] = addresses[0];
                    return addresses[0];
                }
            }
            catch { }

            if (alwaysTryFallback || UseFallbackDns || !_initialized)
            {
                var ip = ResolveWithFallbackDns(hostname);
                if (ip != null)
                {
                    _dnsCache[hostname] = ip;
                    return ip;
                }
            }

            return null;
        }

        public static HttpWebRequest CreateWebRequest(string url)
        {
            var uri = new Uri(url);

            if (!UseFallbackDns)
            {
                try
                {
                    Dns.GetHostAddresses(uri.Host);
                    return (HttpWebRequest)WebRequest.Create(url);
                }
                catch
                {
                    if (!_initialized) Initialize();
                }
            }

            if (UseFallbackDns)
            {
                var ip = ResolveHostname(uri.Host, alwaysTryFallback: true);
                if (ip != null)
                {
                    var builder = new UriBuilder(uri) { Host = ip.ToString() };
                    var request = (HttpWebRequest)WebRequest.Create(builder.Uri);
                    request.Host = uri.Host;
                    return request;
                }
            }

            return (HttpWebRequest)WebRequest.Create(url);
        }

        private static void StartProxy()
        {
            try
            {
                // Find an available port
                _proxyListener = new TcpListener(IPAddress.Loopback, 0);
                _proxyListener.Start();
                _proxyPort = ((IPEndPoint)_proxyListener.LocalEndpoint).Port;
                _proxyCts = new CancellationTokenSource();
                _proxyRunning = true;

                Logger.Log($"Started DNS proxy on port {_proxyPort}");

                // Accept connections in background
                Task.Run(() => ProxyAcceptLoop(_proxyCts.Token));
            }
            catch (Exception ex)
            {
                Logger.Log($"Failed to start DNS proxy: {ex.Message}", LogLevel.WARNING);
                _proxyRunning = false;
            }
        }

        private static void StopProxy()
        {
            _proxyRunning = false;
            _proxyCts?.Cancel();
            try { _proxyListener?.Stop(); } catch { }
        }

        private static async Task ProxyAcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _proxyRunning)
            {
                try
                {
                    var client = await _proxyListener.AcceptTcpClientAsync();
                    _ = HandleProxyClient(client, ct);
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Logger.Log($"Proxy accept error: {ex.Message}", LogLevel.WARNING);
                }
            }
        }

        private static async Task HandleProxyClient(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    client.ReceiveTimeout = client.SendTimeout = 30000;

                    var buffer = new byte[8192];
                    int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                    if (bytesRead == 0) return;

                    string request = Encoding.ASCII.GetString(buffer, 0, bytesRead);
                    string[] lines = request.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;

                    string[] requestLine = lines[0].Split(' ');
                    if (requestLine.Length < 2) return;

                    if (requestLine[0] == "CONNECT")
                        // HTTPS proxy - tunnel mode
                        await HandleConnectRequest(stream, requestLine[1], ct);
                    else
                        // HTTP proxy - forward mode
                        await HandleHttpRequest(stream, request, requestLine[1], ct);
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Logger.Log($"Proxy client error: {ex.Message}", LogLevel.WARNING);
            }
        }

        private static async Task HandleConnectRequest(NetworkStream clientStream, string target, CancellationToken ct)
        {
            // Parse host:port. Only HTTPS (port 443) to public addresses is tunnelled.
            int colon = target.LastIndexOf(':');
            string host = colon > 0 ? target.Substring(0, colon) : target;
            int port = 443;
            if (colon > 0 && !int.TryParse(target.Substring(colon + 1), out port))
                port = -1;

            if (port != 443 || string.IsNullOrEmpty(host) || host.IndexOfAny(new[] { ':', '[', ']' }) >= 0)
            {
                Logger.Log($"DNS proxy refused CONNECT to {target}", LogLevel.WARNING);
                await SendResponse(clientStream, "HTTP/1.1 403 Forbidden\r\n\r\n", ct);
                return;
            }

            // Resolve hostname
            IPAddress ip = ResolveHostname(host, alwaysTryFallback: true);
            if (ip == null)
            {
                await SendResponse(clientStream, "HTTP/1.1 502 Bad Gateway\r\n\r\n", ct);
                return;
            }
            if (!IsPublicAddress(ip))
            {
                Logger.Log($"DNS proxy refused CONNECT to {host} ({ip}): not a public address", LogLevel.WARNING);
                await SendResponse(clientStream, "HTTP/1.1 403 Forbidden\r\n\r\n", ct);
                return;
            }

            try
            {
                // Connect to target
                using (var targetClient = new TcpClient())
                {
                    await targetClient.ConnectAsync(ip, port);
                    using (var targetStream = targetClient.GetStream())
                    {
                        // Send 200 OK to client
                        await SendResponse(clientStream, "HTTP/1.1 200 Connection Established\r\n\r\n", ct);
                        // Tunnel data bidirectionally
                        await Task.WhenAny(RelayData(clientStream, targetStream, ct), RelayData(targetStream, clientStream, ct));
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"CONNECT tunnel error to {host}: {ex.Message}", LogLevel.WARNING);
                await SendResponse(clientStream, "HTTP/1.1 502 Bad Gateway\r\n\r\n", ct);
            }
        }

        private static async Task HandleHttpRequest(NetworkStream clientStream, string request, string url, CancellationToken ct)
        {
            try
            {
                // Plain HTTP is forwarded only to port 80 on public addresses
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttp || uri.Port != 80)
                {
                    Logger.Log($"DNS proxy refused HTTP request to {url}", LogLevel.WARNING);
                    await SendResponse(clientStream, "HTTP/1.1 403 Forbidden\r\n\r\n", ct);
                    return;
                }

                IPAddress ip = ResolveHostname(uri.Host, alwaysTryFallback: true);
                if (ip == null)
                {
                    await SendResponse(clientStream, "HTTP/1.1 502 Bad Gateway\r\n\r\n", ct);
                    return;
                }
                if (!IsPublicAddress(ip))
                {
                    Logger.Log($"DNS proxy refused HTTP request to {uri.Host} ({ip}): not a public address", LogLevel.WARNING);
                    await SendResponse(clientStream, "HTTP/1.1 403 Forbidden\r\n\r\n", ct);
                    return;
                }

                using (var targetClient = new TcpClient())
                {
                    await targetClient.ConnectAsync(ip, 80);
                    using (var targetStream = targetClient.GetStream())
                    {
                        // Modify request to use relative path
                        string modifiedRequest = request.Replace(url, uri.PathAndQuery);
                        byte[] requestBytes = Encoding.ASCII.GetBytes(modifiedRequest);
                        await targetStream.WriteAsync(requestBytes, 0, requestBytes.Length, ct);

                        // Relay response
                        await RelayData(targetStream, clientStream, ct);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"HTTP proxy error: {ex.Message}", LogLevel.WARNING);
            }
        }

        private static async Task SendResponse(NetworkStream stream, string response, CancellationToken ct)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(response);
            try { await stream.WriteAsync(bytes, 0, bytes.Length, ct); } catch { }
        }

        private static async Task RelayData(NetworkStream from, NetworkStream to, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            try
            {
                int bytesRead;
                while ((bytesRead = await from.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    await to.WriteAsync(buffer, 0, bytesRead, ct);
            }
            catch { }
        }
    }
}