using AndroidSideloader.Models;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidSideloader.Utilities
{
    /// <summary>
    /// Provides the short-lived API key used for public-mirror requests, including caching and refresh.
    /// The key is requested from the mirror itself: <c>{public.json baseUri}key</c>. No mirror host is
    /// hard-coded; any mirror configured through public.json is used, but only over https.
    /// </summary>
    public static class MirrorKeyProvider
    {
        // Never ask the key service more than once per this interval, even after a 403.
        private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(60);
        // Back-off after key_pending, network errors and unexpected responses.
        private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(60);
        // Back-off after the service rejects the build secret (invalid / retired / suspended),
        // or when the mirror has no key endpoint at all.
        private static readonly TimeSpan RejectedBackoff = TimeSpan.FromMinutes(10);
        // Back-off after 429 when the response has no usable Retry-After.
        private static readonly TimeSpan SlowDownBackoff = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MaxSlowDownBackoff = TimeSpan.FromHours(1);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // The mirror only accepts requests whose User-Agent contains "rclone/v1.7".
        private static readonly string KeyRequestUserAgent = $"rclone/v1.76.0 Rookie/{Updater.LocalVersion}";

        private static readonly byte[] CacheEntropy = Encoding.UTF8.GetBytes("Rookie.MirrorKeyCache.v1");
        private static readonly Regex InstallIdRegex = new Regex("^[A-Za-z0-9_-]{8,64}$", RegexOptions.Compiled);
        private static readonly Regex ApiKeyRegex = new Regex("^[A-Za-z0-9._~+/=-]+$", RegexOptions.Compiled);
        // rclone reads the :http: backend's "headers" option from this variable.
        private const string RcloneHeadersVariable = "RCLONE_HTTP_HEADERS";
        // rclone (Go) reports "403 Forbidden" even over HTTP/2; .NET's HttpClient reports "403 (Forbidden)".
        private static readonly Regex Status403Regex = new Regex(@"\b403\s*\(?Forbidden", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly object _lock = new object();
        private static readonly string _clientId = ReadBuildMetadata("CLIENT_ID");
        private static readonly string _buildSecret = ReadBuildMetadata("BUILD_SECRET");

        // Set from any thread by SetActiveConfig (no lock, so the UI thread never waits on a key request);
        // applied under _lock by SyncConfigLocked.
        private static volatile ActiveConfig _activeConfig;
        private static string _appliedConfigId;

        private static CachedKey _current;
        private static bool _cacheLoaded;
        private static bool _warnedNotConfigured;
        private static bool _warnedNoKey;
        // The mirror answered 404/405 at its key endpoint: it doesn't use keys, so requests go out without one.
        private static bool _mirrorHasNoKeyEndpoint;
        private static string _dnsCheckedMirrorHost;
        private static DateTime _nextAttemptUtc = DateTime.MinValue;

        private enum FetchStatus { Success, Pending, Rejected, SlowDown, NoKeyService, Failed }

        private sealed class ActiveConfig
        {
            public string BaseUri;
            public string Id;
        }

        private class CachedKey
        {
            [JsonProperty("apiKey")] public string ApiKey { get; set; }
            [JsonProperty("baseUri")] public string BaseUri { get; set; }
            [JsonProperty("refreshAfter")] public DateTime RefreshAfter { get; set; }
            [JsonProperty("expiresAt")] public DateTime ExpiresAt { get; set; }
            [JsonProperty("fetchedAt")] public DateTime FetchedAt { get; set; }
            // Fingerprint of the public.json the key was issued for (see ConfigFingerprint).
            [JsonProperty("configId")] public string ConfigId { get; set; }
        }

        /// <summary>True when both the client ID and build secret were embedded at build time.</summary>
        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_clientId) && !string.IsNullOrWhiteSpace(_buildSecret);

        /// <summary>Fingerprint of the public.json in use, or null if none is loaded.</summary>
        public static string ActiveConfigId => _activeConfig?.Id;

        /// <summary>
        /// True if <paramref name="value"/> is an absolute https URL with a host, and no user info,
        /// query, fragment, whitespace or control characters. Any host is allowed.
        /// </summary>
        public static bool IsValidMirrorUri(string value, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return false;
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri parsed))
                return false;
            if (parsed.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrEmpty(parsed.Host) ||
                !string.IsNullOrEmpty(parsed.UserInfo) ||
                !string.IsNullOrEmpty(parsed.Query) ||
                !string.IsNullOrEmpty(parsed.Fragment))
            {
                return false;
            }
            uri = parsed;
            return true;
        }

        /// <summary>
        /// Tells the provider which public.json is in use. Called whenever MainForm.PublicConfigFile is set.
        /// If the config differs from the one the cached key was issued for, the cached key is dropped
        /// on the next key access, because a new config may point at a different service.
        /// </summary>
        public static void SetActiveConfig(PublicConfig config)
        {
            _activeConfig = config == null || string.IsNullOrWhiteSpace(config.BaseUri)
                ? null
                : new ActiveConfig { BaseUri = config.BaseUri.Trim(), Id = ConfigFingerprint(config) };
        }

        /// <summary>
        /// Returns a usable API key, requesting a new one from the mirror's key endpoint when the cached key
        /// is past its refreshAfter time. Returns null if no unexpired key is available.
        /// May block on network I/O (and, while the service reports key_pending with no cached key,
        /// for up to a minute) — never call it from the UI thread.
        /// </summary>
        public static string GetApiKey()
        {
            lock (_lock)
            {
                EnsureCacheLoaded();
                SyncConfigLocked();

                DateTime now = DateTime.UtcNow;
                if (_current != null && now < _current.RefreshAfter)
                    return _current.ApiKey;

                if (now >= _nextAttemptUtc)
                    FetchLocked(allowPendingWait: true);

                return UsableKeyLocked();
            }
        }

        /// <summary>
        /// Returns the mirror base URI issued with the current key, or <paramref name="fallback"/>
        /// (the baseUri from public.json) when no key has been obtained or the issued one isn't https.
        /// </summary>
        public static string GetBaseUri(string fallback)
        {
            lock (_lock)
            {
                EnsureCacheLoaded();
                SyncConfigLocked();
                string baseUri = _current?.BaseUri;
                return !string.IsNullOrWhiteSpace(baseUri) && IsValidMirrorUri(baseUri, out _) ? baseUri : fallback;
            }
        }

        /// <summary>
        /// True if <paramref name="key"/> looks like an API key: only URL-safe and base64 characters, so it can
        /// go into an HTTP header (and rclone's comma-separated header list) as is.
        /// </summary>
        public static bool IsValidApiKey(string key)
        {
            return !string.IsNullOrEmpty(key) && key.Length <= 4096 && ApiKeyRegex.IsMatch(key);
        }

        /// <summary>
        /// Removes the mirror key from an rclone environment. Call it before any rclone command that isn't a
        /// public-mirror request, when the process start info may be reused.
        /// </summary>
        public static void ClearRcloneKey(IDictionary<string, string> environment)
        {
            environment?.Remove(RcloneHeadersVariable);
        }

        /// <summary>
        /// Prepares a public-mirror rclone request to <paramref name="targetUrl"/>: builds the arguments, and puts
        /// the key in <paramref name="environment"/> (<c>RCLONE_HTTP_HEADERS</c>) rather than on the command line,
        /// where other programs could read it. Returns false, builds nothing, removes any key from the environment
        /// and sets <paramref name="error"/> if the request must not be sent: the URL isn't a valid https URL (so
        /// the key never goes out over plain http), or no key is available for a mirror that needs one (the
        /// mirror would only answer 403).
        /// </summary>
        public static bool TryBuildRcloneArgs(string apiKey, string targetUrl, IDictionary<string, string> environment, out string args, out string error)
        {
            args = null;
            error = null;
            ClearRcloneKey(environment);
            if (!IsValidMirrorUri(targetUrl, out _))
            {
                Logger.Log($"Refusing public mirror request: the mirror URL must be an https:// URL ({targetUrl}).", LogLevel.ERROR);
                error = "The mirror URL in public.json must start with https://";
                return false;
            }

            if (!string.IsNullOrEmpty(apiKey) && !IsValidApiKey(apiKey))
            {
                Logger.Log("Ignoring a public mirror API key with unexpected characters.", LogLevel.ERROR);
                apiKey = null;
            }

            if (string.IsNullOrWhiteSpace(apiKey) && IsKeyRequired())
            {
                lock (_lock)
                {
                    if (!_warnedNoKey)
                    {
                        _warnedNoKey = true;
                        Logger.Log("No public mirror API key is available; not contacting the mirror.", LogLevel.WARNING);
                    }
                }
                error = "No API key is available for the public mirror right now. Try again later.";
                return false;
            }

            // One request at a time, one retry, so an error reaches the mirror once or twice, not in a burst.
            args = " --tpslimit 1 --tpslimit-burst 1 --retries 1 --low-level-retries 2";
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                // The :http: backend's "headers" option: a comma-separated name,value list. The key has no commas or quotes.
                environment[RcloneHeadersVariable] = "X-API-Key," + apiKey;
            }
            return true;
        }

        // A key is needed unless this build can't request one (no embedded credentials; the request then
        // goes out without a key and the mirror decides) or the mirror said it has no key endpoint.
        private static bool IsKeyRequired()
        {
            return IsConfigured && !_mirrorHasNoKeyEndpoint;
        }

        /// <summary>
        /// Call after the mirror rejected <paramref name="rejectedKey"/> and no other key could be obtained.
        /// Drops it from the cache, so the next launch asks the key service instead of reusing a known-bad key.
        /// </summary>
        public static void MarkRejected(string rejectedKey)
        {
            if (string.IsNullOrEmpty(rejectedKey))
                return;
            lock (_lock)
            {
                EnsureCacheLoaded();
                if (_current != null && string.Equals(_current.ApiKey, rejectedKey, StringComparison.Ordinal))
                {
                    Logger.Log("Discarding the API key the public mirror rejected.");
                    _current = null;
                    ClearCache();
                }
            }
        }

        /// <summary>True if rclone/HTTP error text indicates the mirror answered 403.</summary>
        public static bool Is403(string errorText)
        {
            return !string.IsNullOrEmpty(errorText) && Status403Regex.IsMatch(errorText);
        }

        /// <summary>
        /// Call after the mirror rejected <paramref name="rejectedKey"/> with a 403.
        /// Requests a new key (at most once per minute) and returns true if a different key is now
        /// available, meaning the caller should retry its request once.
        /// </summary>
        public static bool RefreshAfter403(string rejectedKey)
        {
            lock (_lock)
            {
                EnsureCacheLoaded();
                SyncConfigLocked();
                DateTime now = DateTime.UtcNow;

                // Another caller already replaced the rejected key.
                if (_current != null && now < _current.ExpiresAt &&
                    !string.Equals(_current.ApiKey, rejectedKey, StringComparison.Ordinal))
                {
                    return true;
                }

                if (_current != null && now - _current.FetchedAt < MinRefreshInterval)
                {
                    Logger.Log("Public mirror rejected an API key issued less than a minute ago; not requesting another yet.", LogLevel.WARNING);
                    return false;
                }

                if (now < _nextAttemptUtc)
                    return false;

                Logger.Log("Public mirror returned 403; requesting a new API key.", LogLevel.WARNING);
                bool fetched = FetchLocked(allowPendingWait: false);
                return fetched && _current != null &&
                       !string.Equals(_current.ApiKey, rejectedKey, StringComparison.Ordinal);
            }
        }

        // Must be called with _lock held.
        private static string UsableKeyLocked()
        {
            if (_current != null && DateTime.UtcNow < _current.ExpiresAt)
                return _current.ApiKey;
            return null;
        }

        // Must be called with _lock held, after EnsureCacheLoaded.
        // Drops the cached key if it was issued for a different public.json than the active one.
        private static void SyncConfigLocked()
        {
            ActiveConfig config = _activeConfig;
            if (config == null)
                return;

            if (_current != null && !string.Equals(_current.ConfigId, config.Id, StringComparison.Ordinal))
            {
                Logger.Log("Mirror config changed; discarding the cached API key.");
                _current = null;
                ClearCache();
            }

            if (!string.Equals(_appliedConfigId, config.Id, StringComparison.Ordinal))
            {
                if (_appliedConfigId != null)
                {
                    // A different mirror: the old throttle, DNS check and key-endpoint state belong to the old one.
                    _nextAttemptUtc = DateTime.MinValue;
                    _dnsCheckedMirrorHost = null;
                    _mirrorHasNoKeyEndpoint = false;
                }
                _appliedConfigId = config.Id;
            }
        }

        // Must be called with _lock held. Returns true if a new key was stored.
        private static bool FetchLocked(bool allowPendingWait)
        {
            if (!IsConfigured)
            {
                if (!_warnedNotConfigured)
                {
                    _warnedNotConfigured = true;
                    Logger.Log("CLIENT_ID/BUILD_SECRET were not embedded at build time. Public mirror will not work.", LogLevel.WARNING);
                }
                _nextAttemptUtc = DateTime.MaxValue;
                return false;
            }

            ActiveConfig config = _activeConfig;
            if (config == null)
            {
                Logger.Log("No public mirror config is loaded; cannot request an API key.", LogLevel.WARNING);
                return false;
            }

            if (!IsValidMirrorUri(config.BaseUri, out Uri baseUri))
            {
                Logger.Log($"Not requesting an API key: the public.json baseUri must be an https:// URL ({config.BaseUri}).", LogLevel.ERROR);
                _nextAttemptUtc = DateTime.UtcNow + RejectedBackoff;
                return false;
            }
            Uri endpoint = KeyEndpointFor(baseUri);

            for (int pass = 0; ; pass++)
            {
                FetchStatus status = RequestKey(endpoint, out CachedKey fresh, out TimeSpan? retryAfter);
                DateTime now = DateTime.UtcNow;

                switch (status)
                {
                    case FetchStatus.Success:
                        fresh.ConfigId = config.Id;
                        _current = fresh;
                        _mirrorHasNoKeyEndpoint = false;
                        _warnedNoKey = false;
                        // Guards against a tight loop if the local clock is ahead of the server's.
                        _nextAttemptUtc = now + MinRefreshInterval;
                        SaveCache(fresh);
                        Logger.Log($"Obtained public mirror API key (refresh after {fresh.RefreshAfter:u}, expires {fresh.ExpiresAt:u}).");
                        CheckMirrorHostDns(fresh.BaseUri);
                        return true;

                    case FetchStatus.Pending:
                        if (allowPendingWait && pass == 0 && UsableKeyLocked() == null)
                        {
                            Logger.Log("Public mirror key is pending; trying again in one minute.", LogLevel.WARNING);
                            Thread.Sleep(RetryBackoff);
                            continue;
                        }
                        _nextAttemptUtc = now + RetryBackoff;
                        return false;

                    case FetchStatus.SlowDown:
                        TimeSpan wait = retryAfter.HasValue && retryAfter.Value > RetryBackoff ? retryAfter.Value : SlowDownBackoff;
                        if (wait > MaxSlowDownBackoff) wait = MaxSlowDownBackoff;
                        Logger.Log($"Mirror key endpoint asked us to slow down (429); next attempt in {wait.TotalMinutes:0} min.", LogLevel.WARNING);
                        _nextAttemptUtc = now + wait;
                        return false;

                    case FetchStatus.NoKeyService:
                        _mirrorHasNoKeyEndpoint = true;
                        _nextAttemptUtc = now + RejectedBackoff;
                        return false;

                    case FetchStatus.Rejected:
                        _nextAttemptUtc = now + RejectedBackoff;
                        return false;

                    default:
                        _nextAttemptUtc = now + RetryBackoff;
                        return false;
                }
            }
        }

        // The key endpoint is the mirror's baseUri followed by "key", e.g. https://mirror.example/key.
        private static Uri KeyEndpointFor(Uri baseUri)
        {
            string text = baseUri.GetLeftPart(UriPartial.Path);
            if (!text.EndsWith("/", StringComparison.Ordinal))
                text += "/";
            return new Uri(new Uri(text), "key");
        }

        // The mirror requires HTTPS + HTTP/2 + an rclone User-Agent for the key request too.
        // .NET Framework's HttpWebRequest only speaks HTTP/1.1, so this uses WinHttpHandler (Windows 10+).
        private static FetchStatus RequestKey(Uri endpoint, out CachedKey key, out TimeSpan? retryAfter)
        {
            key = null;
            retryAfter = null;
            try
            {
                string payload = JsonConvert.SerializeObject(new
                {
                    client_id = _clientId,
                    build_secret = _buildSecret,
                    install_id = GetInstallId(),
                    app_version = Updater.LocalVersion
                });

                var handler = new WinHttpHandler
                {
                    WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseWinInetProxy,
                    AutomaticRedirection = false
                };
                IWebProxy proxy = GetProxy();
                if (proxy != null)
                {
                    handler.WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseCustomProxy;
                    handler.Proxy = proxy;
                }

                using (var client = new HttpClient(handler, disposeHandler: true) { Timeout = RequestTimeout })
                using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
                {
                    request.Version = new Version(2, 0);
                    request.Headers.TryAddWithoutValidation("User-Agent", KeyRequestUserAgent);
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                    // Run on the thread pool so no synchronization context can deadlock the wait.
                    using (HttpResponseMessage response = Task.Run(() => client.SendAsync(request)).GetAwaiter().GetResult())
                    {
                        string body = response.Content == null
                            ? string.Empty
                            : (Task.Run(() => response.Content.ReadAsStringAsync()).GetAwaiter().GetResult() ?? string.Empty);
                        int code = (int)response.StatusCode;

                        if (response.Version != null && response.Version.Major < 2)
                            Logger.Log($"Mirror key request used HTTP/{response.Version}; the mirror expects HTTP/2.", LogLevel.WARNING);

                        if (response.IsSuccessStatusCode)
                        {
                            CachedKey parsed = JsonConvert.DeserializeObject<CachedKey>(body);
                            if (parsed == null || string.IsNullOrWhiteSpace(parsed.ApiKey))
                            {
                                Logger.Log("Mirror key endpoint returned a response without an API key.", LogLevel.ERROR);
                                return FetchStatus.Failed;
                            }

                            if (!IsValidApiKey(parsed.ApiKey))
                            {
                                Logger.Log("Mirror key endpoint returned an API key with unexpected characters; not using it.", LogLevel.ERROR);
                                return FetchStatus.Failed;
                            }

                            if (!string.IsNullOrWhiteSpace(parsed.BaseUri) && !IsValidMirrorUri(parsed.BaseUri, out _))
                            {
                                Logger.Log($"Ignoring the non-https baseUri issued with the API key ({parsed.BaseUri}); using public.json's.", LogLevel.WARNING);
                                parsed.BaseUri = null;
                            }

                            Normalize(parsed, DateTime.UtcNow);
                            key = parsed;
                            return FetchStatus.Success;
                        }

                        if (code == 503 && body.IndexOf("key_pending", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return FetchStatus.Pending;
                        }

                        if (code == 429)
                        {
                            retryAfter = response.Headers.RetryAfter?.Delta
                                ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
                            return FetchStatus.SlowDown;
                        }

                        if (code == 403)
                        {
                            string reason = new[] { "invalid", "retired", "suspended" }
                                .FirstOrDefault(r => body.IndexOf(r, StringComparison.OrdinalIgnoreCase) >= 0) ?? "unknown";
                            Logger.Log($"Mirror key endpoint rejected this build (reason: {reason}). The build secret must be replaced and Rookie rebuilt.", LogLevel.ERROR);
                            return FetchStatus.Rejected;
                        }

                        if (code == 404 || code == 405)
                        {
                            Logger.Log($"Mirror at {endpoint.Host} has no key endpoint (HTTP {code}); continuing without an API key.", LogLevel.WARNING);
                            return FetchStatus.NoKeyService;
                        }

                        Logger.Log($"Mirror key endpoint returned HTTP {code}.", LogLevel.ERROR);
                        return FetchStatus.Failed;
                    }
                }
            }
            catch (Exception ex)
            {
                Exception inner = ex is AggregateException agg ? agg.Flatten().InnerException ?? ex : ex;
                Logger.Log($"Could not reach the mirror key endpoint at {endpoint.Host}: {inner.Message}", LogLevel.ERROR);
                return FetchStatus.Failed;
            }
        }

        private static void Normalize(CachedKey key, DateTime now)
        {
            key.FetchedAt = now;
            key.RefreshAfter = ToUtc(key.RefreshAfter);
            key.ExpiresAt = ToUtc(key.ExpiresAt);

            if (key.ExpiresAt == default(DateTime))
                key.ExpiresAt = key.RefreshAfter != default(DateTime) ? key.RefreshAfter : now.AddHours(1);
            if (key.RefreshAfter == default(DateTime) || key.RefreshAfter > key.ExpiresAt)
                key.RefreshAfter = key.ExpiresAt;
        }

        private static DateTime ToUtc(DateTime value)
        {
            if (value == default(DateTime)) return value;
            switch (value.Kind)
            {
                case DateTimeKind.Utc: return value;
                case DateTimeKind.Local: return value.ToUniversalTime();
                default: return DateTime.SpecifyKind(value, DateTimeKind.Utc);
            }
        }

        // Identifies a public.json by its mirror URL and password, so reformatting the file doesn't count
        // as a change but pointing it at another mirror (or another password) does.
        private static string ConfigFingerprint(PublicConfig config)
        {
            string baseUri = config.BaseUri?.Trim() ?? string.Empty;
            if (Uri.TryCreate(baseUri, UriKind.Absolute, out Uri parsed))
                baseUri = parsed.GetLeftPart(UriPartial.Path);
            baseUri = baseUri.TrimEnd('/');

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(baseUri + "\n" + (config.Password ?? string.Empty)));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static IWebProxy GetProxy()
        {
            var settings = SettingsManager.Instance;
            if (settings.useProxy &&
                !string.IsNullOrEmpty(settings.ProxyAddress) &&
                !string.IsNullOrEmpty(settings.ProxyPort))
            {
                return new WebProxy($"http://{settings.ProxyAddress}:{settings.ProxyPort}");
            }

            string dnsProxy = DnsHelper.ProxyUrl;
            if (!string.IsNullOrEmpty(dnsProxy))
                return new WebProxy(dnsProxy);

            return null; // system default
        }

        // Random per-install ID for the key service's usage numbers. Not derived from the device.
        private static string GetInstallId()
        {
            var settings = SettingsManager.Instance;
            string id = settings.MirrorInstallId;
            if (string.IsNullOrEmpty(id) || !InstallIdRegex.IsMatch(id))
            {
                id = Guid.NewGuid().ToString("N");
                settings.MirrorInstallId = id;
                settings.Save();
            }
            return id;
        }

        // Must be called with _lock held.
        private static void EnsureCacheLoaded()
        {
            if (_cacheLoaded) return;
            _cacheLoaded = true;

            var settings = SettingsManager.Instance;
            string blob = settings.MirrorKeyCache;
            if (string.IsNullOrEmpty(blob)) return;

            try
            {
                byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(blob), CacheEntropy, DataProtectionScope.CurrentUser);
                CachedKey cached = JsonConvert.DeserializeObject<CachedKey>(Encoding.UTF8.GetString(plain));
                if (cached == null || !IsValidApiKey(cached.ApiKey) || DateTime.UtcNow >= cached.ExpiresAt)
                    return;

                ActiveConfig config = _activeConfig;
                if (config != null && !string.Equals(cached.ConfigId, config.Id, StringComparison.Ordinal))
                {
                    // Issued for another public.json (or by a build that didn't record it).
                    Logger.Log("Mirror config changed; discarding the cached API key.");
                    ClearCache();
                    return;
                }

                _current = cached;
                Logger.Log($"Using cached public mirror API key (refresh after {cached.RefreshAfter:u}).");
                CheckMirrorHostDns(cached.BaseUri);
            }
            catch (Exception)
            {
                // Typically a settings.json copied from another machine or user account.
                Logger.Log("Cached public mirror API key could not be read on this machine; a new one will be requested.", LogLevel.WARNING);
                ClearCache();
            }
        }

        private static void ClearCache()
        {
            try
            {
                var settings = SettingsManager.Instance;
                settings.MirrorKeyCache = string.Empty;
                settings.Save();
            }
            catch (Exception ex)
            {
                Logger.Log($"Could not clear the cached public mirror API key: {ex.Message}", LogLevel.WARNING);
            }
        }

        private static void SaveCache(CachedKey key)
        {
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(key));
                byte[] protectedBytes = ProtectedData.Protect(plain, CacheEntropy, DataProtectionScope.CurrentUser);

                var settings = SettingsManager.Instance;
                settings.MirrorKeyCache = Convert.ToBase64String(protectedBytes);
                settings.Save();
            }
            catch (Exception ex)
            {
                Logger.Log($"Could not cache the public mirror API key: {ex.Message}", LogLevel.WARNING);
            }
        }

        // The key response may point at a different mirror host than public.json; make sure it resolves.
        private static void CheckMirrorHostDns(string baseUri)
        {
            string host = TryGetHost(baseUri);
            if (string.IsNullOrEmpty(host) ||
                string.Equals(host, _dnsCheckedMirrorHost, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _dnsCheckedMirrorHost = host;

            string publicJsonHost = TryGetHost(_activeConfig?.BaseUri);
            if (string.Equals(host, publicJsonHost, StringComparison.OrdinalIgnoreCase))
                return; // already checked when public.json was loaded

            Logger.Log($"Public mirror host from key response: {host}");
            try { DnsHelper.TestHostnameDns(host); }
            catch (Exception ex) { Logger.Log($"DNS check for {host} failed: {ex.Message}", LogLevel.WARNING); }
        }

        private static string TryGetHost(string uri)
        {
            return IsValidMirrorUri(uri, out Uri parsed) ? parsed.Host : null;
        }

        private static string ReadBuildMetadata(string key)
        {
            try
            {
                foreach (var metadata in Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>())
                {
                    if (metadata.Key == key && !string.IsNullOrWhiteSpace(metadata.Value))
                        return metadata.Value.Trim();
                }
            }
            catch { }
            return null;
        }
    }
}
