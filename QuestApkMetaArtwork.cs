using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace AndroidSideloader
{
    internal sealed class QuestApkMetaArtworkAsset
    {
        public string PackageId { get; set; }
        public string SourceUri { get; set; }
        public string SourceVersion { get; set; }
        public string Sha256 { get; set; }
        public string FilePath { get; set; }
        public string Extension { get; set; }
    }

    internal sealed class QuestApkMetaArtworkAssets
    {
        public QuestApkMetaArtworkAsset Icon { get; set; }
        public QuestApkMetaArtworkAsset Landscape { get; set; }
    }

    internal static class QuestApkMetaArtwork
    {
        private const string MetadataRoot = "https://raw.githubusercontent.com/threethan/MetaMetadata/main/data/common/";
        private static readonly TimeSpan MetadataRefresh = TimeSpan.FromHours(24);
        private const int MaxMetadataBytes = 2 * 1024 * 1024;
        private const int MaxArtworkBytes = 20 * 1024 * 1024;
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(25) };

        private sealed class CacheRecord
        {
            public string PackageId { get; set; }
            public CacheImage Icon { get; set; }
            public CacheImage Landscape { get; set; }
            public DateTime CheckedUtc { get; set; }
            public bool ArtworkFieldsChecked { get; set; }

            // Read old cache files produced when only the square icon was cached.
            public string SourceUri { get; set; }
            public string SourceVersion { get; set; }
            public string Sha256 { get; set; }
            public string Extension { get; set; }
        }

        private sealed class CacheImage
        {
            public string SourceUri { get; set; }
            public string SourceVersion { get; set; }
            public string Sha256 { get; set; }
            public string Extension { get; set; }
        }

        private sealed class MetadataNotFoundException : Exception { }

        public static async Task<QuestApkMetaArtworkAssets> GetAsync(string originalPackageId, Action<string> log, CancellationToken token)
        {
            if (!QuestApkRenamerRules.IsValidPackageId(originalPackageId)) return null;
            string directory = Path.Combine(QuestRenamerSettings.DataRoot, "artwork", originalPackageId);
            string recordPath = Path.Combine(directory, "metadata-cache.json");
            CacheRecord cached = ReadRecord(recordPath, originalPackageId);
            QuestApkMetaArtworkAssets cachedAssets = ValidateCached(directory, cached);
            if (cached != null && cached.ArtworkFieldsChecked && DateTime.UtcNow - cached.CheckedUtc < MetadataRefresh)
            {
                if (cachedAssets != null)
                {
                    log?.Invoke("MetaMetadata artwork cache hit for " + originalPackageId + FormatHashes(cachedAssets) + ".");
                    return cachedAssets;
                }
                log?.Invoke("MetaMetadata has no cached icon or banner for " + originalPackageId + "; preserving the APK's original artwork.");
                return null;
            }

            try
            {
                System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                token.ThrowIfCancellationRequested();
                string metadataUrl = MetadataRoot + Uri.EscapeDataString(originalPackageId) + ".json";
                byte[] metadataBytes = await GetBytesAsync(metadataUrl, MaxMetadataBytes, token, true).ConfigureAwait(false);
                JObject metadata = JObject.Parse(Encoding.UTF8.GetString(metadataBytes));
                string version = ((string)metadata["version"] ?? "") + ":" + ((string)metadata["versioncode"] ?? "");
                string iconUrl = (string)metadata["icon"];
                string landscapeUrl = (string)metadata["landscape"];
                QuestApkMetaArtworkAsset icon = await LoadImageAsync(originalPackageId, "icon", iconUrl, version, directory, cachedAssets?.Icon, log, token).ConfigureAwait(false);
                QuestApkMetaArtworkAsset landscape = await LoadImageAsync(originalPackageId, "landscape", landscapeUrl, version, directory, cachedAssets?.Landscape, log, token).ConfigureAwait(false);
                var result = icon == null && landscape == null ? null : new QuestApkMetaArtworkAssets { Icon = icon, Landscape = landscape };
                var newRecord = new CacheRecord
                {
                    PackageId = originalPackageId,
                    Icon = ToCacheImage(icon),
                    Landscape = ToCacheImage(landscape),
                    CheckedUtc = DateTime.UtcNow,
                    ArtworkFieldsChecked = true
                };
                Directory.CreateDirectory(directory);
                WriteAtomically(recordPath, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(newRecord, Formatting.Indented)));
                if (result == null) log?.Invoke("MetaMetadata has neither icon nor landscape artwork for " + originalPackageId + "; preserving the APK's original artwork.");
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (MetadataNotFoundException)
            {
                log?.Invoke("MetaMetadata has no entry for " + originalPackageId + "; preserving the APK's original artwork.");
                return null;
            }
            catch (Exception ex)
            {
                if (cachedAssets != null)
                {
                    log?.Invoke("MetaMetadata refresh failed for " + originalPackageId + "; using validated cached artwork." + FormatHashes(cachedAssets) + " " + ex.Message);
                    return cachedAssets;
                }
                log?.Invoke("MetaMetadata artwork unavailable for " + originalPackageId + "; preserving the APK's original artwork. " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static async Task<QuestApkMetaArtworkAsset> LoadImageAsync(string packageId, string kind, string imageUrl, string version, string directory, QuestApkMetaArtworkAsset cachedAsset, Action<string> log, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                log?.Invoke("MetaMetadata has no " + kind + " artwork for " + packageId + "; preserving the APK's original " + kind + ".");
                return null;
            }
            try
            {
                Uri artworkUri;
                if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out artworkUri) || artworkUri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("MetaMetadata returned an invalid or non-HTTPS " + kind + " URL.");
                string sourceKey = Sha256Text(imageUrl + "\0" + version);
                if (cachedAsset != null && string.Equals(cachedAsset.SourceUri, imageUrl, StringComparison.Ordinal) && string.Equals(cachedAsset.SourceVersion, version, StringComparison.Ordinal))
                {
                    log?.Invoke("MetaMetadata " + kind + " cache hit for " + packageId + " (SHA-256 " + cachedAsset.Sha256 + ").");
                    return cachedAsset;
                }

                string urlExtension = GetUrlExtension(artworkUri);
                if (urlExtension.Length > 0 && File.Exists(Path.Combine(directory, sourceKey + urlExtension)))
                {
                    string cachedPath = Path.Combine(directory, sourceKey + urlExtension);
                    byte[] cachedBytes = File.ReadAllBytes(cachedPath);
                    string cachedExtension = ValidateImage(cachedBytes);
                    if (!string.Equals(urlExtension, cachedExtension, StringComparison.OrdinalIgnoreCase)) cachedPath = Path.Combine(directory, sourceKey + cachedExtension);
                    string hash = Sha256Bytes(cachedBytes);
                    log?.Invoke("MetaMetadata " + kind + " source cache hit for " + packageId + " (SHA-256 " + hash + ").");
                    return NewAsset(packageId, imageUrl, version, hash, cachedPath, cachedExtension);
                }

                byte[] artwork = await GetBytesAsync(imageUrl, MaxArtworkBytes, token).ConfigureAwait(false);
                string format = ValidateImage(artwork);
                string sha256 = Sha256Bytes(artwork);
                Directory.CreateDirectory(directory);
                string finalCachePath = Path.Combine(directory, sourceKey + format);
                WriteAtomically(finalCachePath, artwork);
                log?.Invoke("Downloaded and validated MetaMetadata " + kind + " for " + packageId + " (" + format.TrimStart('.') + ", SHA-256 " + sha256 + ").");
                return NewAsset(packageId, imageUrl, version, sha256, finalCachePath, format);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (cachedAsset != null)
                {
                    log?.Invoke("Could not refresh MetaMetadata " + kind + " for " + packageId + "; using validated cached artwork. " + ex.GetBaseException().Message);
                    return cachedAsset;
                }
                log?.Invoke("MetaMetadata " + kind + " unavailable for " + packageId + "; preserving the APK's original " + kind + ". " + ex.GetBaseException().Message);
                return null;
            }
        }

        private static QuestApkMetaArtworkAsset NewAsset(string packageId, string uri, string version, string hash, string path, string extension)
        {
            return new QuestApkMetaArtworkAsset { PackageId = packageId, SourceUri = uri, SourceVersion = version, Sha256 = hash, FilePath = path, Extension = extension };
        }

        private static CacheImage ToCacheImage(QuestApkMetaArtworkAsset asset)
        {
            return asset == null ? null : new CacheImage { SourceUri = asset.SourceUri, SourceVersion = asset.SourceVersion, Sha256 = asset.Sha256, Extension = asset.Extension };
        }

        private static string FormatHashes(QuestApkMetaArtworkAssets assets)
        {
            return " icon=" + (assets.Icon?.Sha256 ?? "none") + " landscape=" + (assets.Landscape?.Sha256 ?? "none");
        }

        public static void Embed(string decodedFolder, QuestApkMetaArtworkAssets artwork, Action<string> log)
        {
            if (artwork == null || artwork.Icon == null && artwork.Landscape == null) return;
            string manifestPath = Path.Combine(decodedFolder, "AndroidManifest.xml");
            XDocument document = XDocument.Load(manifestPath, LoadOptions.PreserveWhitespace);
            XNamespace android = "http://schemas.android.com/apk/res/android";
            XElement root = document.Root;
            XElement application = root?.Element("application");
            if (application == null) throw new InvalidDataException("Cannot embed MetaMetadata artwork because the decoded manifest has no application element.");

            string iconReference = null;
            string bannerReference = null;
            if (artwork.Icon != null)
            {
                string resourceName = "rookie_meta_artwork_" + Sha256Text(artwork.Icon.PackageId + "\0" + artwork.Icon.Sha256).Substring(0, 12);
                string resourceDirectory = Path.Combine(decodedFolder, "res", "mipmap-nodpi");
                Directory.CreateDirectory(resourceDirectory);
                File.Copy(artwork.Icon.FilePath, Path.Combine(resourceDirectory, resourceName + artwork.Icon.Extension), true);
                iconReference = "@mipmap/" + resourceName;
                application.SetAttributeValue(android + "icon", iconReference);
                if (application.Attribute(android + "roundIcon") != null) application.SetAttributeValue(android + "roundIcon", iconReference);
                int launcherEntries = 0;
                foreach (XElement component in application.Elements().Where(e => e.Name.LocalName == "activity" || e.Name.LocalName == "activity-alias"))
                {
                    bool launcher = component.Elements().Where(e => e.Name.LocalName == "intent-filter").Any(filter =>
                    {
                        bool main = filter.Elements().Any(e => e.Name.LocalName == "action" && (string)e.Attribute(android + "name") == "android.intent.action.MAIN");
                        bool category = filter.Elements().Any(e => e.Name.LocalName == "category" &&
                            ((string)e.Attribute(android + "name") == "android.intent.category.LAUNCHER" || (string)e.Attribute(android + "name") == "com.oculus.intent.category.VR"));
                        return main && category;
                    });
                    if (!launcher) continue;
                    component.SetAttributeValue(android + "icon", iconReference);
                    if (component.Attribute(android + "roundIcon") != null) component.SetAttributeValue(android + "roundIcon", iconReference);
                    launcherEntries++;
                }
                log?.Invoke("Embedded MetaMetadata square artwork as " + iconReference + " and applied it to " + launcherEntries + " launcher component(s); source SHA-256 " + artwork.Icon.Sha256 + ".");
            }

            if (artwork.Landscape != null && IsQuestVrApplication(application, android))
            {
                string resourceName = "rookie_meta_banner_" + Sha256Text(artwork.Landscape.PackageId + "\0" + artwork.Landscape.Sha256).Substring(0, 12);
                string resourceDirectory = Path.Combine(decodedFolder, "res", "drawable-nodpi");
                Directory.CreateDirectory(resourceDirectory);
                File.Copy(artwork.Landscape.FilePath, Path.Combine(resourceDirectory, resourceName + artwork.Landscape.Extension), true);
                bannerReference = "@drawable/" + resourceName;
                application.SetAttributeValue(android + "banner", bannerReference);
                log?.Invoke("Embedded MetaMetadata VR banner as application android:banner=" + bannerReference + "; source SHA-256 " + artwork.Landscape.Sha256 + ".");
            }
            else if (artwork.Landscape != null)
                log?.Invoke("Preserved the existing application banner because the manifest does not identify a Quest VR application.");
            document.Save(manifestPath, SaveOptions.DisableFormatting);
        }

        private static bool IsQuestVrApplication(XElement application, XNamespace android)
        {
            string[] vrMetadata = { "com.oculus.ossplash", "com.samsung.android.vr.application.mode", "com.oculus.intent.category.VR" };
            if (application.Elements().Where(e => e.Name.LocalName == "meta-data")
                .Any(e => vrMetadata.Contains((string)e.Attribute(android + "name"), StringComparer.Ordinal))) return true;

            return application.Elements().Where(e => e.Name.LocalName == "activity" || e.Name.LocalName == "activity-alias")
                .SelectMany(component => component.Elements().Where(e => e.Name.LocalName == "intent-filter"))
                .Any(filter =>
                {
                    bool main = filter.Elements().Any(e => e.Name.LocalName == "action" && (string)e.Attribute(android + "name") == "android.intent.action.MAIN");
                    bool questVr = filter.Elements().Any(e => e.Name.LocalName == "category" && (string)e.Attribute(android + "name") == "com.oculus.intent.category.VR");
                    return main && questVr;
                });
        }

        private static async Task<byte[]> GetBytesAsync(string url, int limit, CancellationToken token, bool missingMetadataIsUnavailable = false)
        {
            using (HttpResponseMessage response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (missingMetadataIsUnavailable && response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new MetadataNotFoundException();
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > limit)
                    throw new InvalidDataException("MetaMetadata response exceeds the allowed size.");
                using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int count;
                    while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        if (output.Length + count > limit) throw new InvalidDataException("MetaMetadata response exceeds the allowed size.");
                        output.Write(buffer, 0, count);
                    }
                    return output.ToArray();
                }
            }
        }

        private static CacheRecord ReadRecord(string path, string packageId)
        {
            try
            {
                if (!File.Exists(path)) return null;
                CacheRecord record = JsonConvert.DeserializeObject<CacheRecord>(File.ReadAllText(path));
                if (record == null || !string.Equals(record.PackageId, packageId, StringComparison.Ordinal)) return null;
                if (record.Icon == null && !string.IsNullOrWhiteSpace(record.SourceUri))
                    record.Icon = new CacheImage { SourceUri = record.SourceUri, SourceVersion = record.SourceVersion, Sha256 = record.Sha256, Extension = record.Extension };
                return record;
            }
            catch { return null; }
        }

        private static QuestApkMetaArtworkAssets ValidateCached(string directory, CacheRecord record)
        {
            if (record == null) return null;
            var assets = new QuestApkMetaArtworkAssets
            {
                Icon = ValidateCachedImage(directory, record.PackageId, record.Icon),
                Landscape = ValidateCachedImage(directory, record.PackageId, record.Landscape)
            };
            return assets.Icon == null && assets.Landscape == null ? null : assets;
        }

        private static QuestApkMetaArtworkAsset ValidateCachedImage(string directory, string packageId, CacheImage record)
        {
            try
            {
                if (record == null || !new[] { ".png", ".jpg", ".webp" }.Contains(record.Extension, StringComparer.OrdinalIgnoreCase) || !Uri.TryCreate(record.SourceUri, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
                string sourceKey = Sha256Text(record.SourceUri + "\0" + (record.SourceVersion ?? ""));
                string path = Path.Combine(directory, sourceKey + record.Extension);
                if (!File.Exists(path)) return null;
                byte[] bytes = File.ReadAllBytes(path);
                string extension = ValidateImage(bytes);
                string hash = Sha256Bytes(bytes);
                if (!string.Equals(extension, record.Extension, StringComparison.OrdinalIgnoreCase) || !string.Equals(hash, record.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
                return NewAsset(packageId, record.SourceUri, record.SourceVersion, hash, path, extension);
            }
            catch { return null; }
        }

        private static string ValidateImage(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 12) throw new InvalidDataException("The artwork file is empty or truncated.");
            int width = 0, height = 0;
            if (bytes.Length >= 24 && bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71 && bytes[12] == 73 && bytes[13] == 72 && bytes[14] == 68 && bytes[15] == 82)
            {
                width = ReadBigEndianInt(bytes, 16); height = ReadBigEndianInt(bytes, 20);
                using (var stream = new MemoryStream(bytes, false)) using (var image = System.Drawing.Image.FromStream(stream, false, true))
                { if (image.Width != width || image.Height != height) throw new InvalidDataException("PNG dimensions do not match its decoded image."); }
                return CheckDimensions(width, height, ".png");
            }
            if (bytes[0] == 0xff && bytes[1] == 0xd8)
            {
                using (var stream = new MemoryStream(bytes, false)) using (var image = System.Drawing.Image.FromStream(stream, false, true))
                { width = image.Width; height = image.Height; }
                return CheckDimensions(width, height, ".jpg");
            }
            if (Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP")
            {
                if (bytes.Length < 30 || BitConverter.ToUInt32(bytes, 4) + 8 > bytes.Length) throw new InvalidDataException("The WebP artwork is truncated.");
                string chunk = Encoding.ASCII.GetString(bytes, 12, 4);
                if (chunk == "VP8X") { width = 1 + ReadLittle24(bytes, 24); height = 1 + ReadLittle24(bytes, 27); }
                else if (chunk == "VP8 " && bytes.Length >= 30 && bytes[23] == 0x9d && bytes[24] == 0x01 && bytes[25] == 0x2a)
                { width = BitConverter.ToUInt16(bytes, 26) & 0x3fff; height = BitConverter.ToUInt16(bytes, 28) & 0x3fff; }
                else if (chunk == "VP8L" && bytes.Length >= 25 && bytes[20] == 0x2f)
                {
                    int b1 = bytes[21], b2 = bytes[22], b3 = bytes[23], b4 = bytes[24];
                    width = 1 + b1 + ((b2 & 0x3f) << 8);
                    height = 1 + (b2 >> 6) + (b3 << 2) + ((b4 & 0x0f) << 10);
                }
                return CheckDimensions(width, height, ".webp");
            }
            throw new InvalidDataException("MetaMetadata artwork is not a supported PNG, JPEG, or WebP image.");
        }

        private static string CheckDimensions(int width, int height, string extension)
        {
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192) throw new InvalidDataException("Artwork dimensions are invalid or exceed 8192 pixels.");
            return extension;
        }

        private static string GetUrlExtension(Uri uri)
        {
            string extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            return extension == ".jpeg" ? ".jpg" : extension;
        }

        private static int ReadBigEndianInt(byte[] bytes, int offset) => (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
        private static int ReadLittle24(byte[] bytes, int offset) => bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);
        private static string Sha256Text(string text) => Sha256Bytes(Encoding.UTF8.GetBytes(text ?? ""));
        private static string Sha256Bytes(byte[] bytes)
        { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }

        private static void WriteAtomically(string path, byte[] bytes)
        {
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
