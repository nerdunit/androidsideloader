using AndroidSideloader.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    public static class QuestApkRenamerRules
    {
        private static readonly Regex PackagePattern = new Regex(@"^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValidPackageId(string value) => !string.IsNullOrWhiteSpace(value) && PackagePattern.IsMatch(value.Trim());

        public static string SuggestPackageId(string source, string tag)
        {
            if (!IsValidPackageId(source)) throw new InvalidDataException("The source package ID is invalid.");
            tag = (tag ?? "mr").Trim().TrimStart('.').ToLowerInvariant();
            if (!Regex.IsMatch(tag, "^[a-z][a-z0-9_]{0,15}$")) throw new InvalidDataException("The package tag must start with a letter and use 1–16 characters.");
            var parts = source.Trim().Split('.').ToList();
            if (!parts[1].Equals(tag, StringComparison.OrdinalIgnoreCase)) parts.Insert(1, tag);
            return string.Join(".", parts);
        }

        public static string GenerateUniquePackageId(string source, string tag, string stableSuffix, Func<string, bool> isCollision)
        {
            string suggested = SuggestPackageId(source, tag);
            string suffix = Regex.Replace(stableSuffix ?? "", "[^A-Za-z0-9_]", "").ToLowerInvariant();
            if (suffix.Length < 6) throw new InvalidDataException("A stable package-ID suffix of at least six characters is required to resolve collisions.");
            suffix = suffix.Substring(0, Math.Min(12, suffix.Length));
            if (!suggested.Equals(source, StringComparison.OrdinalIgnoreCase) && (isCollision == null || !isCollision(suggested))) return suggested;
            string candidate = suggested + ".auto" + suffix;
            int attempt = 0;
            while (isCollision(candidate))
            {
                attempt++;
                candidate = suggested + ".auto" + suffix + attempt.ToString();
                if (!IsValidPackageId(candidate)) throw new InvalidDataException("Unable to generate a valid unique package ID for this APK.");
            }
            return candidate;
        }

        public static Task<T> RouteInstallationAsync<T>(bool featureEnabled, bool automaticRenameEnabled, Func<CancellationToken, Task<T>> automaticInstall, Func<CancellationToken, Task<T>> originalInstall, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return featureEnabled && automaticRenameEnabled ? automaticInstall(token) : originalInstall(token);
        }

        public static string RewriteIdentityReferences(string text, string sourcePackage, string targetPackage)
        {
            if (!IsValidPackageId(sourcePackage) || !IsValidPackageId(targetPackage)) throw new InvalidDataException("Source and target package IDs must be valid.");
            var pattern = new Regex(@"(?<![A-Za-z0-9_.])" + Regex.Escape(sourcePackage) + @"(?![A-Za-z0-9_])(?<tail>(?:\.[A-Za-z_$][A-Za-z0-9_$]*)*)", RegexOptions.CultureInvariant);
            return pattern.Replace(text, match => LooksLikeClass(match.Groups["tail"].Value) ? match.Value : targetPackage + match.Groups["tail"].Value);
        }

        public static string RenameObbFileName(string name, string oldPackage, string newPackage)
        {
            if (!IsValidPackageId(oldPackage) || !IsValidPackageId(newPackage)) throw new InvalidDataException("Source and target package IDs must be valid.");
            var match = Regex.Match(name ?? "", @"^(main|patch)(?:\.([A-Za-z0-9_-]+))?\.([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+)\.obb$", RegexOptions.IgnoreCase);
            if (!match.Success) return name;
            if (!match.Groups[3].Value.Equals(oldPackage, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The OBB belongs to a different package ID.");
            return match.Groups[1].Value + (match.Groups[2].Success ? "." + match.Groups[2].Value : "") + "." + newPackage + ".obb";
        }

        public static bool HasNativeLibraries(string decodedFolder) => Directory.Exists(Path.Combine(decodedFolder, "lib")) && Directory.GetFiles(Path.Combine(decodedFolder, "lib"), "*.so", SearchOption.AllDirectories).Length > 0;

        public static bool HasLegacyOculusLoader(string apkPath)
        {
            using (var archive = ZipFile.OpenRead(apkPath))
                return archive.Entries.Any(entry => string.Equals(entry.FullName.Replace('\\', '/').Trim('/'), "lib/arm64-v8a/libovrplatformloader.so", StringComparison.OrdinalIgnoreCase));
        }

        public static void ApplyVerifiedOculusLoaderPatch(string decodedFolder, string replacementPath, string expectedSha256)
        {
            if (string.IsNullOrWhiteSpace(expectedSha256) || !Regex.IsMatch(expectedSha256, "^[A-Fa-f0-9]{64}$")) throw new InvalidDataException("A valid pinned SHA-256 digest is required for the compatibility patch.");
            if (!File.Exists(replacementPath) || !HashFileForRules(replacementPath).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The older-firmware patch asset is missing or failed its SHA-256 integrity check.");
            string destination = Path.Combine(decodedFolder, "lib", "arm64-v8a", "libovrplatformloader.so");
            if (!File.Exists(destination)) throw new InvalidDataException("This APK does not contain an ARM64 Oculus platform loader to replace.");
            string staged = destination + ".patch-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(replacementPath, staged);
                if (!HashFileForRules(staged).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The copied compatibility patch failed SHA-256 verification.");
                File.Replace(staged, destination, null);
            }
            finally { try { if (File.Exists(staged)) File.Delete(staged); } catch { } }
        }

        private static string HashFileForRules(string path)
        {
            using (var stream = File.OpenRead(path)) using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        public static string QualifyComponentName(string value, string packageId)
        {
            if (string.IsNullOrEmpty(value) || !IsValidPackageId(packageId)) return value;
            if (value.StartsWith(".", StringComparison.Ordinal)) return packageId + value;
            if (value.IndexOf('.') < 0) return packageId + "." + value;
            return value;
        }

        private static bool LooksLikeClass(string continuation)
        {
            foreach (string segment in continuation.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries))
                if (segment.IndexOf('$') >= 0 || (segment.Length > 0 && char.IsUpper(segment[0]) && (segment.Length <= 2 || segment.Any(char.IsLower)))) return true;
            return false;
        }
    }

    internal sealed class QuestRenamerOptions
    {
        public bool Enabled { get; set; }
        public bool AutoRenameBeforeInstall { get; set; }
        public string OutputDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Rookie Renamed APKs");
        public string DefaultTag { get; set; } = "mr";
        public bool CopyObbs { get; set; } = true;
        public bool VerifyBuild { get; set; } = true;
        public bool OlderFirmwarePatch { get; set; }
        public bool AutomaticPreflight { get; set; } = true;
        public bool KeyBackupReminder { get; set; } = true;
        public bool BackupReminderShown { get; set; }
        public bool ChangeDisplayName { get; set; }
        public string LabelSuffix { get; set; } = "";
        public bool RenameJavaPackages { get; set; }
        public bool ReplaceSource { get; set; }
        public bool DeleteSourceAfterInstall { get; set; }
        public string JavaPath { get; set; } = "";
        public string ApktoolPath { get; set; } = "";
        public string SignerPath { get; set; } = "";
        public string KeytoolPath { get; set; } = "";
        public string LastSourceFolder { get; set; } = "";
        public string PreferredDevice { get; set; } = "";
        public bool TutorialSeen { get; set; }
    }

    internal static class QuestRenamerSettings
    {
        private static readonly object Sync = new object();
        private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RookieSideloader", "QuestApkRenamer");
        private static readonly string FilePath = Path.Combine(Root, "settings.json");
        public static string DataRoot => Root;
        public static QuestRenamerOptions Current { get; private set; } = Load();

        private static QuestRenamerOptions Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonConvert.DeserializeObject<QuestRenamerOptions>(File.ReadAllText(FilePath)) ?? new QuestRenamerOptions();
            }
            catch { }
            return new QuestRenamerOptions();
        }

        public static void Save()
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Root);
                string temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, JsonConvert.SerializeObject(Current, Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
            }
        }
    }

    internal sealed class ApkInspection
    {
        public string ApkPath;
        public string PackageId;
        public string Label;
        public string Version;
        public string Manifest;
        public string Signing;
        public List<string> Obbs = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<string> Permissions = new List<string>();
        public List<string> Components = new List<string>();
        public List<string> NativeAbis = new List<string>();
    }

    internal sealed class RenamerResult
    {
        public string OutputFolder;
        public string ApkPath;
        public string PackageId;
        public List<string> Obbs = new List<string>();
        public List<string> ExtraFiles = new List<string>();
    }

    internal sealed class AutomaticRenameRecord
    {
        public string SourceSha256 { get; set; }
        public string OriginalPackageId { get; set; }
        public string TargetPackageId { get; set; }
        public string OutputFolder { get; set; }
        public string OutputApkSha256 { get; set; }
    }

    internal static class QuestApkRenamer
    {
        private const string ApktoolUrl = "https://github.com/iBotPeaches/Apktool/releases/download/v3.0.3/apktool_3.0.3.jar";
        private const string ApktoolSha256 = "dbf930b076c6b9be08d57c449cacefc3bdd6b71ebd59b3066fc0e1f5b14f9423";
        private const string SignerUrl = "https://github.com/patrickfav/uber-apk-signer/releases/download/v1.3.0/uber-apk-signer-1.3.0.jar";
        private const string SignerSha256 = "e1299fd6fcf4da527dd53735b56127e8ea922a321128123b9c32d619bba1d835";
        private const string JavaUrl = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.12%2B8/OpenJDK21U-jdk_x64_windows_hotspot_21.0.12_8.zip";
        private const string JavaSha256 = "9ba963ee2371874a74185d18bc7bb2ab9407df7683300855ed7606e0662321d0";
        private const string LegacyLoaderSha256 = "1f6d43e6b7b82960efdaf6596953272c32022316375ddca1eddc56e15b026ca2";
        private const string LegacyLoaderUrl = "https://raw.githubusercontent.com/veygax/eventhorizon/9ffe7009ae10601bf72ed57455d31ef051495f84/app/src/main/assets/ovrplatform/libovrplatformloader.so";
        private static readonly SemaphoreSlim AutomaticInstallLock = new SemaphoreSlim(1, 1);
        public static bool ValidPackageId(string value) => QuestApkRenamerRules.IsValidPackageId(value);

        public static string SuggestPackageId(string source, string tag)
        {
            return QuestApkRenamerRules.SuggestPackageId(source, tag);
        }

        public static async Task EnsureToolsAsync(Action<string> log, CancellationToken token)
        {
            var options = QuestRenamerSettings.Current;
            string tools = Path.Combine(QuestRenamerSettings.DataRoot, "tools");
            Directory.CreateDirectory(tools);
            if (string.IsNullOrWhiteSpace(options.ApktoolPath))
            {
                options.ApktoolPath = Path.Combine(tools, "apktool.jar");
                await DownloadVerifiedAsync(ApktoolUrl, options.ApktoolPath, ApktoolSha256, log, token).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(options.SignerPath))
            {
                options.SignerPath = Path.Combine(tools, "uber-apk-signer.jar");
                await DownloadVerifiedAsync(SignerUrl, options.SignerPath, SignerSha256, log, token).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(options.JavaPath)) options.JavaPath = FindExecutable("java.exe", "java");
            if (string.IsNullOrWhiteSpace(options.KeytoolPath)) options.KeytoolPath = FindExecutable("keytool.exe", "keytool");
            if (!File.Exists(options.JavaPath) || !File.Exists(options.KeytoolPath))
            {
                await InstallJavaRuntimeAsync(tools, log, token).ConfigureAwait(false);
                if (!File.Exists(options.JavaPath)) options.JavaPath = Path.Combine(tools, "java", "bin", "java.exe");
                if (!File.Exists(options.KeytoolPath)) options.KeytoolPath = Path.Combine(tools, "java", "bin", "keytool.exe");
            }
            QuestRenamerSettings.Save();
            if (!File.Exists(options.JavaPath)) throw new FileNotFoundException("Java is required. Install a JDK/JRE and set its java.exe path in Quest APK Renamer settings.");
            if (!File.Exists(options.KeytoolPath)) throw new FileNotFoundException("Java keytool is required. Install a JDK and set its keytool.exe path in settings.");
            if (!File.Exists(options.ApktoolPath) || !File.Exists(options.SignerPath)) throw new FileNotFoundException("Apktool or the APK signer is missing. Use Repair tools in Quest APK Renamer settings.");
        }

        public static async Task RepairToolsAsync(Action<string> log, CancellationToken token)
        {
            var options = QuestRenamerSettings.Current;
            string tools = Path.Combine(QuestRenamerSettings.DataRoot, "tools");
            Directory.CreateDirectory(tools);
            options.ApktoolPath = Path.Combine(tools, "apktool.jar");
            options.SignerPath = Path.Combine(tools, "uber-apk-signer.jar");
            await DownloadVerifiedAsync(ApktoolUrl, options.ApktoolPath, ApktoolSha256, log, token).ConfigureAwait(false);
            await DownloadVerifiedAsync(SignerUrl, options.SignerPath, SignerSha256, log, token).ConfigureAwait(false);
            await InstallJavaRuntimeAsync(tools, log, token).ConfigureAwait(false);
            options.JavaPath = Path.Combine(tools, "java", "bin", "java.exe");
            options.KeytoolPath = Path.Combine(tools, "java", "bin", "keytool.exe");
            QuestRenamerSettings.Save();
        }

        private static async Task InstallJavaRuntimeAsync(string tools, Action<string> log, CancellationToken token)
        {
            string archive = Path.Combine(tools, "temurin-jdk-21.0.12.zip");
            await DownloadVerifiedAsync(JavaUrl, archive, JavaSha256, log, token).ConfigureAwait(false);
            string stage = Path.Combine(tools, "runtime-stage-" + Guid.NewGuid().ToString("N"));
            string linked = Path.Combine(tools, "java-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                log("Extracting the SHA-256 verified Java runtime archive.");
                using (var zip = ZipFile.OpenRead(archive))
                {
                    string root = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
                    foreach (var entry in zip.Entries)
                    {
                        token.ThrowIfCancellationRequested();
                        string target = Path.GetFullPath(Path.Combine(stage, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Java runtime archive contains an unsafe path.");
                        if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal)) Directory.CreateDirectory(target);
                        else { Directory.CreateDirectory(Path.GetDirectoryName(target)); using (var input = entry.Open()) using (var output = File.Create(target)) input.CopyTo(output); }
                    }
                }
                string jlink = Directory.GetFiles(stage, "jlink.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (jlink == null) throw new FileNotFoundException("The verified Java archive did not contain jlink.exe.");
                log("Creating the Java runtime needed by Apktool, signing, and identity management.");
                await RunAsync(jlink, new[] { "--add-modules", "java.base,java.desktop,java.logging", "--strip-debug", "--no-header-files", "--no-man-pages", "--compress=2", "--output", linked }, Path.GetDirectoryName(jlink), log, token).ConfigureAwait(false);
                if (!File.Exists(Path.Combine(linked, "bin", "java.exe")) || !File.Exists(Path.Combine(linked, "bin", "keytool.exe"))) throw new InvalidDataException("The created Java runtime is missing java.exe or keytool.exe.");
                string destination = Path.Combine(tools, "java"); string previous = destination + ".previous-" + Guid.NewGuid().ToString("N");
                if (Directory.Exists(destination)) Directory.Move(destination, previous);
                try { Directory.Move(linked, destination); }
                catch { if (Directory.Exists(previous) && !Directory.Exists(destination)) Directory.Move(previous, destination); throw; }
                try { if (Directory.Exists(previous)) Directory.Delete(previous, true); } catch { log("A previous managed Java runtime remains at " + previous); }
                try { File.Delete(archive); } catch { }
            }
            finally { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } try { if (Directory.Exists(linked)) Directory.Delete(linked, true); } catch { } }
        }

        private static string FindExecutable(string exe, string command)
        {
            string javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!string.IsNullOrWhiteSpace(javaHome))
            {
                string candidate = Path.Combine(javaHome, "bin", exe);
                if (File.Exists(candidate)) return candidate;
            }
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { string candidate = Path.Combine(dir.Trim('"'), exe); if (File.Exists(candidate)) return candidate; } catch { }
            }
            return command;
        }

        private static async Task DownloadVerifiedAsync(string url, string destination, string expectedHash, Action<string> log, CancellationToken token)
        {
            if (File.Exists(destination) && HashFile(destination).Equals(expectedHash, StringComparison.OrdinalIgnoreCase)) return;
            log("Downloading verified APK processing tool: " + Path.GetFileName(destination));
            string staging = destination + ".download";
            using (var client = new System.Net.Http.HttpClient())
            using (var response = await client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    await input.CopyToAsync(output, 81920, token).ConfigureAwait(false);
            }
            if (!HashFile(staging).Equals(expectedHash, StringComparison.OrdinalIgnoreCase)) { File.Delete(staging); throw new InvalidDataException("Downloaded tool failed SHA-256 verification: " + destination); }
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(staging, destination);
            log("Tool installed and SHA-256 verified.");
        }

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create()) using (var stream = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

        private static async Task<string> RunAsync(string executable, IEnumerable<string> args, string workingDirectory, Action<string> log, CancellationToken token, int timeoutMilliseconds = 0)
        {
            token.ThrowIfCancellationRequested();
            var info = new ProcessStartInfo { FileName = executable, Arguments = string.Join(" ", args.Select(Quote)), WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var process = new Process { StartInfo = info })
            {
                process.Start();
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                using (token.Register(() => { try { process.Kill(); } catch { } }))
                {
                    bool exited = timeoutMilliseconds <= 0
                        ? await Task.Run(() => { process.WaitForExit(); return true; }, token).ConfigureAwait(false)
                        : await Task.Run(() => process.WaitForExit(timeoutMilliseconds), token).ConfigureAwait(false);
                    if (!exited) { try { process.Kill(); } catch { } process.WaitForExit(); }
                    token.ThrowIfCancellationRequested();
                    if (!exited) throw new TimeoutException(Path.GetFileName(executable) + " timed out.");
                }
                string output = await stdout.ConfigureAwait(false);
                string error = await stderr.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(output)) log(output.Trim());
                if (!string.IsNullOrWhiteSpace(error)) log(error.Trim());
                if (!process.HasExited) { try { process.Kill(); } catch { } throw new TimeoutException(Path.GetFileName(executable) + " timed out."); }
                if (process.ExitCode != 0) throw new InvalidOperationException(Path.GetFileName(executable) + " exited with code " + process.ExitCode + ". " + (error.Length > 0 ? error.Trim() : output.Trim()));
                return output + Environment.NewLine + error;
            }
        }

        public static async Task<ApkInspection> InspectAsync(string source, Action<string> log, CancellationToken token)
        {
            string apk = ResolveApk(source);
            await EnsureToolsAsync(log, token).ConfigureAwait(false);
            string work = Path.Combine(Path.GetTempPath(), "rookie-apk-inspect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string decoded = Path.Combine(work, "decoded");
                await RunAsync(QuestRenamerSettings.Current.JavaPath, new[] { "-jar", QuestRenamerSettings.Current.ApktoolPath, "d", "-f", "--no-src", apk, "-o", decoded }, work, log, token).ConfigureAwait(false);
                string manifest = File.ReadAllText(Path.Combine(decoded, "AndroidManifest.xml"));
                var match = Regex.Match(manifest, "<manifest\\b[^>]*\\bpackage=\"([^\"]+)\"", RegexOptions.IgnoreCase);
                if (!match.Success || !ValidPackageId(match.Groups[1].Value)) throw new InvalidDataException("Apktool did not find a valid package ID in AndroidManifest.xml.");
                string label = Regex.Match(manifest, "<application\\b[^>]*\\bandroid:label=\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                var result = new ApkInspection { ApkPath = apk, PackageId = match.Groups[1].Value, Label = label, Manifest = manifest, Version = Regex.Match(manifest, "android:versionName=\"([^\"]*)\"").Groups[1].Value };
                result.Permissions.AddRange(Regex.Matches(manifest, "<uses-permission(?:-sdk-\\d+)?\\b[^>]*android:name=\"([^\"]+)\"", RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal));
                result.Components.AddRange(Regex.Matches(manifest, "<(activity|activity-alias|service|receiver|provider)\\b[^>]*android:name=\"([^\"]+)\"", RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Groups[1].Value + ": " + m.Groups[2].Value));
                string nativeRoot = Path.Combine(decoded, "lib");
                if (Directory.Exists(nativeRoot)) result.NativeAbis.AddRange(Directory.GetDirectories(nativeRoot).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                string folder = Path.GetDirectoryName(apk);
                EnsureRegularDirectory(folder);
                result.Obbs.AddRange(FindAssociatedObbs(folder, result.PackageId));
                if (QuestApkRenamerRules.HasNativeLibraries(decoded)) result.Warnings.Add("Native libraries are present. Java class names will be kept unchanged to preserve JNI compatibility.");
                result.Signing = "Original signing entries: " + ReadSigningEntries(apk);
                return result;
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }

        private static IEnumerable<string> FindAssociatedObbs(string folder, string packageId)
        {
            foreach (string file in SafeFiles(folder, "*.obb"))
            {
                if (!Path.GetDirectoryName(file).Equals(folder, StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileName(file);
                if (Regex.IsMatch(name, @"^(?:main|patch)(?:\.[A-Za-z0-9_-]+)?\." + Regex.Escape(packageId) + @"\.obb$", RegexOptions.IgnoreCase)) yield return file;
            }
            string packageFolder = Path.Combine(folder, packageId);
            if (Directory.Exists(packageFolder))
            {
                EnsureRegularDirectory(packageFolder);
                foreach (string file in SafeFiles(packageFolder, "*.obb")) yield return file;
            }
        }

        private static string ReadSigningEntries(string apk)
        {
            using (var zip = ZipFile.OpenRead(apk)) return string.Join(", ", zip.Entries.Where(e => e.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)).Select(e => e.FullName).Take(12));
        }

        public static string ResolveApk(string source)
        {
            if (File.Exists(source) && string.Equals(Path.GetExtension(source), ".apk", StringComparison.OrdinalIgnoreCase))
            {
                EnsureRegularFile(source);
                return Path.GetFullPath(source);
            }
            if (!Directory.Exists(source)) throw new FileNotFoundException("Select an APK file or a game folder containing one.", source);
            EnsureRegularDirectory(source);
            var apks = Directory.GetFiles(source, "*.apk", SearchOption.TopDirectoryOnly);
            if (apks.Length == 0) throw new FileNotFoundException("The selected folder does not contain a base APK.");
            if (apks.Length > 1) apks = apks.Where(p => !Path.GetFileName(p).StartsWith("split_", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(p).StartsWith("config.", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (apks.Length != 1) throw new InvalidDataException("The folder contains multiple possible base APK files. Select the base APK directly.");
            EnsureRegularFile(apks[0]);
            return Path.GetFullPath(apks[0]);
        }

        private static void EnsureRegularFile(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked APK files are not supported.");
        }

        private static void EnsureRegularDirectory(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked game folders are not supported for APK processing.");
        }

        private static IEnumerable<string> SafeFiles(string root, string pattern)
        {
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                foreach (string file in Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    yield return file;
                }
                foreach (string child in Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                }
            }
        }

        public static async Task<RenamerResult> BuildAsync(string source, string targetPackage, string outputRoot, Action<string> log, Action<int> progress, CancellationToken token)
        {
            return await BuildAsync(source, targetPackage, outputRoot, "", log, progress, token).ConfigureAwait(false);
        }

        public static async Task<RenamerResult> BuildAsync(string source, string targetPackage, string outputRoot, string appLabel, Action<string> log, Action<int> progress, CancellationToken token, bool forceSignatureVerification = false)
        {
            if (!ValidPackageId(targetPackage)) throw new InvalidDataException("Enter a valid Android package ID.");
            var inspection = await InspectAsync(source, log, token).ConfigureAwait(false);
            if (QuestRenamerSettings.Current.AutomaticPreflight)
            {
                using (var apk = ZipFile.OpenRead(inspection.ApkPath))
                {
                    if (apk.Entries.Count == 0 || !apk.Entries.Any(entry => string.Equals(entry.FullName, "AndroidManifest.xml", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Preflight failed: APK archive is empty or has no AndroidManifest.xml.");
                }
                if (!ValidPackageId(inspection.PackageId) || !ValidPackageId(targetPackage)) throw new InvalidDataException("Preflight failed: source or target package ID is invalid.");
                log("Preflight passed: APK archive, manifest, and package IDs are valid.");
            }
            if (string.Equals(inspection.PackageId, targetPackage, StringComparison.Ordinal)) throw new InvalidDataException("Choose a different package ID to install the renamed app beside the original.");
            string sourceRoot = Path.GetDirectoryName(inspection.ApkPath);
            string output = Path.GetFullPath(outputRoot);
            if (Directory.Exists(output) && (File.GetAttributes(output) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("A linked output folder cannot be replaced safely.");
            if (IsInside(output, sourceRoot) || IsInside(sourceRoot, output)) throw new InvalidDataException("Output and source folders must not overlap.");
            if (Directory.Exists(output) && Directory.GetFileSystemEntries(output).Length > 0) throw new IOException("Output folder already exists and is not empty: " + output);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            string stage = output + ".staging-" + Guid.NewGuid().ToString("N");
            string work = Path.Combine(Path.GetTempPath(), "rookie-apk-build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage); Directory.CreateDirectory(work);
            try
            {
                progress(5);
                string decoded = Path.Combine(work, "decoded");
                await RunAsync(QuestRenamerSettings.Current.JavaPath, new[] { "-jar", QuestRenamerSettings.Current.ApktoolPath, "d", "-f", inspection.ApkPath, "-o", decoded }, work, log, token).ConfigureAwait(false);
                progress(26);
                RewriteDecoded(decoded, inspection.PackageId, targetPackage, QuestRenamerSettings.Current.RenameJavaPackages, log);
                ApplyLabel(decoded, inspection, QuestRenamerSettings.Current, appLabel, log);
                if (QuestRenamerSettings.Current.OlderFirmwarePatch && QuestApkRenamerRules.HasLegacyOculusLoader(inspection.ApkPath))
                {
                    string patch = Path.Combine(QuestRenamerSettings.DataRoot, "tools", "libovrplatformloader.so");
                    await DownloadVerifiedAsync(LegacyLoaderUrl, patch, LegacyLoaderSha256, log, token).ConfigureAwait(false);
                    QuestApkRenamerRules.ApplyVerifiedOculusLoaderPatch(decoded, patch, LegacyLoaderSha256);
                    log("Applied verified older-firmware Oculus loader compatibility patch.");
                }
                if (QuestRenamerSettings.Current.RenameJavaPackages)
                {
                    var jni = QuestApkRenamerRules.HasNativeLibraries(decoded) ? Directory.GetFiles(Path.Combine(decoded, "lib"), "*.so", SearchOption.AllDirectories) : new string[0];
                    if (jni.Length > 0) throw new InvalidDataException("Java namespace rewriting is disabled for this APK because native libraries are present.");
                    log("Java namespace rewrite requested; only package identity references are rewritten to preserve class references.");
                }
                progress(42);
                string unsigned = Path.Combine(work, "rebuilt.apk");
                await RunAsync(QuestRenamerSettings.Current.JavaPath, new[] { "-jar", QuestRenamerSettings.Current.ApktoolPath, "b", decoded, "-o", unsigned }, work, log, token).ConfigureAwait(false);
                if (!File.Exists(unsigned)) throw new IOException("Apktool finished without creating an APK.");
                progress(65);
                string identityRoot = Path.Combine(QuestRenamerSettings.DataRoot, "identities", targetPackage);
                var identity = await LoadOrCreateIdentity(identityRoot, inspection.PackageId, targetPackage, log, token).ConfigureAwait(false);
                string signedFolder = Path.Combine(work, "signed"); Directory.CreateDirectory(signedFolder);
                await RunAsync(QuestRenamerSettings.Current.JavaPath, new[] { "-jar", QuestRenamerSettings.Current.SignerPath, "--apks", unsigned, "--out", signedFolder, "--ks", identity.Item1, "--ksAlias", identity.Item2, "--ksPass", identity.Item3, "--ksKeyPass", identity.Item3, "--allowResign" }, work, log, token).ConfigureAwait(false);
                string signedApk = Directory.GetFiles(signedFolder, "*.apk").FirstOrDefault();
                if (signedApk == null) throw new IOException("APK signer did not produce an APK.");
                if (QuestRenamerSettings.Current.VerifyBuild || forceSignatureVerification)
                    await RunAsync(QuestRenamerSettings.Current.JavaPath, new[] { "-jar", QuestRenamerSettings.Current.SignerPath, "--apks", signedApk, "--onlyVerify" }, work, log, token).ConfigureAwait(false);
                progress(80);
                string finalApk = Path.Combine(stage, targetPackage + ".apk"); File.Copy(signedApk, finalApk);
                var outObbs = new List<string>();
                if (QuestRenamerSettings.Current.CopyObbs && inspection.Obbs.Count > 0)
                {
                    string obbFolder = Path.Combine(stage, "obb", targetPackage); Directory.CreateDirectory(obbFolder);
                    foreach (string obb in inspection.Obbs.Where(File.Exists))
                    {
                        token.ThrowIfCancellationRequested();
                        string name = RewriteObbName(Path.GetFileName(obb), inspection.PackageId, targetPackage);
                        string path = Path.Combine(obbFolder, name); CopyAndHash(obb, path, token); outObbs.Add(path);
                    }
                }
                string originalObbFolder = Path.Combine(sourceRoot, inspection.PackageId);
                var extraFiles = new List<string>();
                if (Directory.Exists(originalObbFolder))
                {
                    string renamedDataFolder = Path.Combine(stage, targetPackage);
                    EnsureRegularDirectory(originalObbFolder);
                    foreach (string file in SafeFiles(originalObbFolder, "*"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (file.EndsWith(".obb", StringComparison.OrdinalIgnoreCase)) continue;
                        string relative = file.Substring(originalObbFolder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string destination = Path.GetFullPath(Path.Combine(renamedDataFolder, relative));
                        if (!destination.StartsWith(Path.GetFullPath(renamedDataFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Unsafe game-data path.");
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)); CopyAndHash(file, destination, token); extraFiles.Add(destination);
                    }
                }
                File.WriteAllText(Path.Combine(stage, "build-report.json"), JsonConvert.SerializeObject(new { source = inspection.ApkPath, originalPackage = inspection.PackageId, packageId = targetPackage, apkSha256 = HashFile(finalApk), builtUtc = DateTime.UtcNow }, Formatting.Indented));
                progress(95);
                token.ThrowIfCancellationRequested();
                if (Directory.Exists(output)) Directory.Delete(output, true);
                Directory.Move(stage, output);
                finalApk = Path.Combine(output, targetPackage + ".apk");
                outObbs = outObbs.Select(p => Path.Combine(output, "obb", targetPackage, Path.GetFileName(p))).ToList();
                progress(100);
                return new RenamerResult { OutputFolder = output, ApkPath = finalApk, PackageId = targetPackage, Obbs = outObbs, ExtraFiles = extraFiles.Select(p => Path.Combine(output, targetPackage, p.Substring(Path.Combine(stage, targetPackage).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))).ToList() };
            }
            catch
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
                throw;
            }
            finally { try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { } }
        }

        private static bool IsInside(string path, string root)
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string basePath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase);
        }

        private static void RewriteDecoded(string decoded, string oldPackage, string newPackage, bool renameJavaPackages, Action<string> log)
        {
            var manifestPath = Path.Combine(decoded, "AndroidManifest.xml");
            string originalManifest = File.ReadAllText(manifestPath);
            string manifest = QualifyRelativeComponents(originalManifest, oldPackage);
            if (!string.Equals(originalManifest, manifest, StringComparison.Ordinal)) File.WriteAllText(manifestPath, manifest, new UTF8Encoding(false));
            var javaPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string root in Directory.GetDirectories(decoded, "smali*", SearchOption.TopDirectoryOnly))
                foreach (string file in Directory.GetFiles(root, "*.smali", SearchOption.AllDirectories))
                    javaPaths.Add(Path.GetFileNameWithoutExtension(file.Substring(root.Length + 1)).Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.'));
            int changed = 0, kept = 0;
            foreach (string file in Directory.GetFiles(decoded, "*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".xml" && ext != ".smali" && ext != ".yml" && ext != ".txt" && ext != ".json") continue;
                var info = new FileInfo(file); if (info.Length > 64L * 1024 * 1024) continue;
                string text = file.Equals(manifestPath, StringComparison.OrdinalIgnoreCase) ? manifest : File.ReadAllText(file);
                List<string> savedManifest = null;
                if (file.Equals(manifestPath, StringComparison.OrdinalIgnoreCase)) text = ProtectManifestValues(text, oldPackage, out savedManifest);
                var pattern = new Regex(@"(?<![A-Za-z0-9_.])" + Regex.Escape(oldPackage) + @"(?![A-Za-z0-9_])(?<tail>(?:\.[A-Za-z_$][A-Za-z0-9_$]*)*)", RegexOptions.CultureInvariant);
                string updated = pattern.Replace(text, m =>
                {
                    string continuation = m.Groups["tail"].Value;
                    string candidatePath = (oldPackage + continuation).Replace('.', '/');
                    bool javaNamespace = javaPaths.Contains(candidatePath) || LooksLikeJavaNamespace(continuation);
                    if (javaNamespace && !renameJavaPackages) { kept++; return m.Value; }
                    changed++; return newPackage + continuation;
                });
                if (file.Equals(manifestPath, StringComparison.OrdinalIgnoreCase)) updated = RestoreManifestValues(updated, savedManifest);
                if (!string.Equals(text, updated, StringComparison.Ordinal)) File.WriteAllText(file, updated, new UTF8Encoding(false));
            }
            if (renameJavaPackages)
            {
                string oldPath = oldPackage.Replace('.', Path.DirectorySeparatorChar);
                string newPath = newPackage.Replace('.', Path.DirectorySeparatorChar);
                foreach (string smaliRoot in Directory.GetDirectories(decoded, "smali*", SearchOption.TopDirectoryOnly))
                {
                    string oldDirectory = Path.Combine(smaliRoot, oldPath);
                    if (!Directory.Exists(oldDirectory)) continue;
                    string newDirectory = Path.Combine(smaliRoot, newPath);
                    if (Directory.Exists(newDirectory)) throw new InvalidDataException("Java namespace destination already exists: " + newDirectory);
                    Directory.CreateDirectory(Path.GetDirectoryName(newDirectory));
                    Directory.Move(oldDirectory, newDirectory);
                }
                string slashPattern = @"(?<![A-Za-z0-9_/])" + Regex.Escape(oldPackage.Replace('.', '/')) + @"(?![A-Za-z0-9_/])";
                foreach (string file in Directory.GetFiles(decoded, "*.smali", SearchOption.AllDirectories))
                {
                    string text = File.ReadAllText(file);
                    string updated = Regex.Replace(text, slashPattern, newPackage.Replace('.', '/'));
                    if (!string.Equals(text, updated, StringComparison.Ordinal)) File.WriteAllText(file, updated, new UTF8Encoding(false));
                }
            }
            log("Rewrote " + changed + " package identity reference(s); preserved " + kept + " Java namespace reference(s).");
            if (QuestApkRenamerRules.HasNativeLibraries(decoded)) log("Native libraries detected; Java class names were preserved for JNI compatibility.");
        }

        private static bool LooksLikeJavaNamespace(string continuation)
        {
            foreach (string segment in continuation.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.IndexOf('$') >= 0) return true;
                if (segment.Length > 0 && char.IsUpper(segment[0]) && (segment.Length <= 2 || segment.Any(char.IsLower))) return true;
            }
            return false;
        }

        private static string QualifyRelativeComponents(string manifest, string original)
        {
            var component = new Regex("<(?:application|activity|activity-alias|service|receiver|provider|instrumentation)\\b[^>]*>", RegexOptions.Singleline);
            var name = new Regex("(android:name=\")([^\"]+)(\")");
            return component.Replace(manifest, m => name.Replace(m.Value, n =>
            {
                string value = n.Groups[2].Value;
                value = QuestApkRenamerRules.QualifyComponentName(value, original);
                return n.Groups[1].Value + value + n.Groups[3].Value;
            }));
        }

        private static string ProtectManifestValues(string text, string packageId, out List<string> saved)
        {
            var savedValues = new List<string>();
            saved = savedValues;
            MatchEvaluator keep = match =>
            {
                int index = savedValues.Count; savedValues.Add(match.Groups[2].Value);
                return match.Groups[1].Value + "__ROOKIE_KEEP_" + index.ToString("D6") + "__" + match.Groups[3].Value;
            };
            var component = new Regex("<(?:application|activity|activity-alias|service|receiver|provider|instrumentation)\\b[^>]*>", RegexOptions.Singleline);
            text = component.Replace(text, tag => Regex.Replace(tag.Value, "(android:name=\")([^\"]+)(\")", m =>
            {
                int index = savedValues.Count; savedValues.Add(m.Groups[2].Value);
                return m.Groups[1].Value + "__ROOKIE_KEEP_" + index.ToString("D6") + "__" + m.Groups[3].Value;
            }));
            text = Regex.Replace(text, "(android:(?:targetActivity|parentActivityName|backupAgent|appComponentFactory|zygotePreloadName)=\")([^\"]+)(\")", m =>
                m.Groups[2].Value == packageId ? m.Value : keep(m));
            text = Regex.Replace(text, "<meta-data\\b[^>]*>", tag =>
            {
                if (!Regex.IsMatch(tag.Value, "android:name=\"(?:android\\.support|androidx\\.core)\\.PARENT_ACTIVITY\"")) return tag.Value;
                return Regex.Replace(tag.Value, "(android:value=\")([^\"]+)(\")", keep);
            }, RegexOptions.Singleline);
            text = Regex.Replace(text, "<queries\\b.*?</queries>", block => Regex.Replace(block.Value, "(<package\\b[^>]*android:name=\")([^\"]+)(\")", m => m.Groups[2].Value == packageId ? m.Value : keep(m), RegexOptions.Singleline), RegexOptions.Singleline);
            text = Regex.Replace(text, "(android:targetPackage=\")([^\"]+)(\")", m => m.Groups[2].Value == packageId ? m.Value : keep(m));
            return text;
        }

        private static string RestoreManifestValues(string text, List<string> saved)
        {
            if (saved == null) return text;
            return Regex.Replace(text, "__ROOKIE_KEEP_(\\d{6})__", m => saved[int.Parse(m.Groups[1].Value)]);
        }

        private static void ApplyLabel(string decoded, ApkInspection inspection, QuestRenamerOptions options, string customLabel, Action<string> log)
        {
            if (!options.ChangeDisplayName && string.IsNullOrWhiteSpace(options.LabelSuffix)) return;
            if (string.IsNullOrWhiteSpace(customLabel) && string.IsNullOrWhiteSpace(options.LabelSuffix)) return;
            string manifestPath = Path.Combine(decoded, "AndroidManifest.xml"); string manifest = File.ReadAllText(manifestPath);
            var label = Regex.Match(manifest, "android:label=\"@string/([^\"]+)\"");
            string original = ResolveLabel(decoded, inspection.Label);
            string text = string.IsNullOrWhiteSpace(customLabel) ? original : customLabel.Trim();
            if (string.IsNullOrWhiteSpace(text)) text = inspection.PackageId;
            if (!string.IsNullOrWhiteSpace(options.LabelSuffix)) text += " " + options.LabelSuffix.Trim();
            if (label.Success)
            {
                string key = label.Groups[1].Value;
                int changed = 0;
                foreach (string file in Directory.GetFiles(Path.Combine(decoded, "res"), "strings.xml", SearchOption.AllDirectories))
                {
                    string content = File.ReadAllText(file);
                    var entry = new Regex("(<string\\b[^>]*\\bname=\"" + Regex.Escape(key) + "\"[^>]*>)(.*?)(</string>)", RegexOptions.Singleline);
                    if (entry.IsMatch(content))
                    {
                        content = entry.Replace(content, m => m.Groups[1].Value + (string.IsNullOrWhiteSpace(customLabel) ? AppendAndroidSuffix(m.Groups[2].Value, options.LabelSuffix) : EscapeAndroidString(text)) + m.Groups[3].Value);
                        File.WriteAllText(file, content, new UTF8Encoding(false)); changed++;
                    }
                }
                if (changed == 0) throw new InvalidDataException("The manifest references a display-name resource that was not found in the decoded files.");
            }
            else
            {
                var app = new Regex("(<application\\b[^>]*\\bandroid:label=\")([^\"]*)(\")");
                if (app.IsMatch(manifest)) manifest = app.Replace(manifest, m => m.Groups[1].Value + System.Security.SecurityElement.Escape(text) + m.Groups[3].Value, 1);
                else throw new InvalidDataException("The Android manifest has no application label to update.");
                File.WriteAllText(manifestPath, manifest, new UTF8Encoding(false));
            }
            log("Application display label updated.");
        }

        private static string ResolveBody(string body) => System.Net.WebUtility.HtmlDecode(Regex.Replace(body, "<[^>]+>", "").Trim());

        private static string EscapeAndroidString(string text)
        {
            string escaped = (text ?? "").Replace("\\", "\\\\").Replace("'", "\\'").Replace("\"", "\\\"");
            if (escaped.StartsWith("@", StringComparison.Ordinal) || escaped.StartsWith("?", StringComparison.Ordinal)) escaped = "\\" + escaped;
            return System.Net.WebUtility.HtmlEncode(escaped);
        }

        private static string AppendAndroidSuffix(string body, string suffix)
        {
            if (string.IsNullOrWhiteSpace(suffix)) return body;
            string trimmed = body.TrimEnd(); string trailing = body.Substring(trimmed.Length);
            if (trimmed.EndsWith("]]>", StringComparison.Ordinal))
                return EscapeAndroidString(ResolveBody(trimmed) + " " + suffix.Trim()) + trailing;
            return trimmed + " " + EscapeAndroidString(suffix.Trim()) + trailing;
        }

        private static string ResolveLabel(string decoded, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            var match = Regex.Match(value, @"^@string/([^\s]+)$");
            if (!match.Success) return value.StartsWith("@", StringComparison.Ordinal) ? "" : value;
            string key = match.Groups[1].Value;
            string resources = Path.Combine(decoded, "res");
            if (!Directory.Exists(resources)) return "";
            foreach (string file in Directory.GetFiles(resources, "strings.xml", SearchOption.AllDirectories))
            {
                string contents = File.ReadAllText(file);
                var entry = Regex.Match(contents, "<string\\b[^>]*\\bname=\"" + Regex.Escape(key) + "\"[^>]*>(.*?)</string>", RegexOptions.Singleline);
                if (entry.Success) return System.Net.WebUtility.HtmlDecode(Regex.Replace(entry.Groups[1].Value, "<[^>]+>", "")).Trim();
            }
            return "";
        }

        private static string RewriteObbName(string name, string oldPackage, string target)
        {
            return QuestApkRenamerRules.RenameObbFileName(name, oldPackage, target);
        }

        private static void CopyAndHash(string source, string destination, CancellationToken token)
        {
            EnsureRegularFile(source);
            string sourceHash = HashFile(source);
            using (var input = File.OpenRead(source)) using (var output = File.Create(destination))
            using (var sha = SHA256.Create())
            {
                byte[] buffer = new byte[1024 * 1024]; int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0) { token.ThrowIfCancellationRequested(); output.Write(buffer, 0, count); sha.TransformBlock(buffer, 0, count, buffer, 0); }
                sha.TransformFinalBlock(new byte[0], 0, 0);
            }
            if (new FileInfo(source).Length != new FileInfo(destination).Length || !HashFile(destination).Equals(sourceHash, StringComparison.OrdinalIgnoreCase)) throw new IOException("SHA-256 output verification failed: " + destination);
        }

        private static async Task<Tuple<string, string, string>> LoadOrCreateIdentity(string folder, string sourcePackage, string targetPackage, Action<string> log, CancellationToken token)
        {
            Directory.CreateDirectory(folder);
            string key = Path.Combine(folder, "identity.p12"), metadata = Path.Combine(folder, "identity.json");
            string alias = "rookie-renamed-app", password;
            bool keyExists = File.Exists(key), metadataExists = File.Exists(metadata);
            if (keyExists != metadataExists) throw new InvalidDataException("The signing identity for " + targetPackage + " is incomplete. Restore its .qarlib backup or remove the incomplete identity explicitly.");
            if (keyExists)
            {
                JObject saved = JObject.Parse(File.ReadAllText(metadata));
                alias = (string)saved["alias"]; password = (string)saved["password"];
                if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(password)) throw new InvalidDataException("The signing identity metadata for " + targetPackage + " is incomplete.");
                await RunAsync(QuestRenamerSettings.Current.KeytoolPath, new[] { "-list", "-keystore", key, "-storepass", password, "-alias", alias }, folder, log, token).ConfigureAwait(false);
            }
            else
            {
                byte[] passwordBytes = new byte[24]; using (var random = RandomNumberGenerator.Create()) random.GetBytes(passwordBytes);
                password = Convert.ToBase64String(passwordBytes).TrimEnd('=').Replace('+', 'a').Replace('/', 'b');
                string stage = Path.Combine(folder, ".identity-stage-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stage);
                string stagedKey = Path.Combine(stage, "identity.p12"); string stagedMetadata = Path.Combine(stage, "identity.json");
                try
                {
                    await RunAsync(QuestRenamerSettings.Current.KeytoolPath, new[] { "-genkeypair", "-noprompt", "-keystore", stagedKey, "-storetype", "PKCS12", "-storepass", password, "-keypass", password, "-alias", alias, "-keyalg", "RSA", "-keysize", "2048", "-validity", "10000", "-dname", "CN=Rookie Sideloader, OU=Local Build, O=Rookie, L=Local, ST=Local, C=US" }, stage, log, token).ConfigureAwait(false);
                    File.WriteAllText(stagedMetadata, JsonConvert.SerializeObject(new { alias, password, original_package = sourcePackage, target_package = targetPackage }, Formatting.Indented));
                    token.ThrowIfCancellationRequested();
                    File.Move(stagedKey, key);
                    try { File.Move(stagedMetadata, metadata); }
                    catch { try { File.Delete(key); } catch { } throw; }
                }
                finally { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } }
            }
            return Tuple.Create(key, alias, password);
        }

        public static string ExportIdentity(string packageId, string destination)
        {
            if (!ValidPackageId(packageId)) throw new InvalidDataException("Invalid package ID.");
            string folder = Path.Combine(QuestRenamerSettings.DataRoot, "identities", packageId);
            if (!File.Exists(Path.Combine(folder, "identity.p12"))) throw new FileNotFoundException("No saved signing identity exists for this package ID.");
            string key = Path.Combine(folder, "identity.p12"), metadata = Path.Combine(folder, "identity.json");
            var identity = JObject.Parse(File.ReadAllText(metadata));
            string original = identity.Value<string>("original_package");
            if (!ValidPackageId(original)) original = packageId;
            string profileId = ProfileId(original, packageId);
            string keyEntry = "identities/" + profileId + "/signing-key.p12";
            string metadataEntry = "identities/" + profileId + "/identity.json";
            var profile = new JObject
            {
                ["id"] = profileId, ["game_name"] = packageId, ["original_package"] = original,
                ["target_package"] = packageId, ["signing_keystore"] = "", ["signing_metadata"] = "",
                ["created_utc"] = DateTime.UtcNow.ToString("o"), ["updated_utc"] = DateTime.UtcNow.ToString("o")
            };
            var files = new JObject
            {
                ["keystore"] = new JObject { ["path"] = keyEntry, ["size"] = new FileInfo(key).Length, ["sha256"] = HashFile(key) },
                ["metadata"] = new JObject { ["path"] = metadataEntry, ["size"] = new FileInfo(metadata).Length, ["sha256"] = HashFile(metadata) }
            };
            var manifest = new JObject
            {
                ["format"] = 1, ["application"] = "Quest APK Renamer", ["created_utc"] = DateTime.UtcNow.ToString("o"),
                ["identities"] = new JArray(new JObject { ["profile"] = profile, ["files"] = files })
            };
            string temporary = destination + ".tmp";
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                WriteZipText(zip.CreateEntry("library.json"), manifest.ToString(Formatting.Indented));
                zip.CreateEntryFromFile(key, keyEntry);
                zip.CreateEntryFromFile(metadata, metadataEntry);
            }
            if (File.Exists(destination)) File.Replace(temporary, destination, null); else File.Move(temporary, destination); return destination;
        }

        public static void ImportIdentity(string packageId, string archive, bool replace)
        {
            if (!ValidPackageId(packageId)) throw new InvalidDataException("Invalid package ID.");
            string folder = Path.Combine(QuestRenamerSettings.DataRoot, "identities", packageId);
            if (Directory.Exists(folder) && Directory.GetFiles(folder).Length > 0 && !replace) throw new IOException("An identity already exists for this application.");
            string stage = folder + ".restore-" + Guid.NewGuid().ToString("N"); Directory.CreateDirectory(stage);
            try
            {
                using (var zip = ZipFile.OpenRead(archive))
                {
                    if (zip.Entries.Sum(e => e.Length) > 128L * 1024 * 1024) throw new InvalidDataException("Identity archive is too large.");
                    var libraryEntry = zip.GetEntry("library.json");
                    if (libraryEntry != null)
                    {
                        if (libraryEntry.Length > 8 * 1024 * 1024) throw new InvalidDataException("Identity archive manifest is too large.");
                        JObject library = JObject.Parse(ReadEntryText(libraryEntry));
                        if (library.Value<int?>("format") != 1) throw new InvalidDataException("Unsupported Quest APK Renamer identity archive format.");
                        JArray identities = library["identities"] as JArray;
                        if (identities == null || identities.Count < 1 || identities.Count > 5000) throw new InvalidDataException("Identity archive has no valid identity entries.");
                        JObject selected = identities.OfType<JObject>().FirstOrDefault(item => string.Equals((string)item["profile"]?["target_package"], packageId, StringComparison.Ordinal));
                        if (selected == null) throw new InvalidDataException("The archive contains no signing identity for " + packageId + ".");
                        JObject profile = selected["profile"] as JObject; JObject artifacts = selected["files"] as JObject;
                        string profileId = (string)profile?["id"];
                        string original = (string)profile?["original_package"];
                        if (!ValidPackageId(original) || !string.Equals(profileId, ProfileId(original, packageId), StringComparison.Ordinal)) throw new InvalidDataException("The identity package mapping in the archive is invalid.");
                        ExtractVerifiedIdentityArtifact(zip, artifacts?["keystore"] as JObject, "identities/" + profileId + "/", "identity.p12", stage);
                        ExtractVerifiedIdentityArtifact(zip, artifacts?["metadata"] as JObject, "identities/" + profileId + "/", "identity.json", stage);
                    }
                    else
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if ((entry.FullName != "identity.p12" && entry.FullName != "identity.json") || entry.Length > 32L * 1024 * 1024) throw new InvalidDataException("Legacy identity archive contains an unexpected or oversized entry.");
                            string dest = Path.Combine(stage, entry.FullName); using (var input = entry.Open()) using (var output = File.Create(dest)) input.CopyTo(output);
                        }
                    }
                }
                if (!File.Exists(Path.Combine(stage, "identity.p12")) || !File.Exists(Path.Combine(stage, "identity.json"))) throw new InvalidDataException("Identity archive is incomplete.");
                JObject metadata = JObject.Parse(File.ReadAllText(Path.Combine(stage, "identity.json")));
                if (string.IsNullOrWhiteSpace((string)metadata["alias"]) || string.IsNullOrWhiteSpace((string)metadata["password"])) throw new InvalidDataException("Identity archive signing metadata is incomplete.");
                string previous = folder + ".previous-" + Guid.NewGuid().ToString("N");
                if (Directory.Exists(folder)) Directory.Move(folder, previous);
                try { Directory.Move(stage, folder); }
                catch { if (Directory.Exists(previous) && !Directory.Exists(folder)) Directory.Move(previous, folder); throw; }
                try { if (Directory.Exists(previous)) Directory.Delete(previous, true); } catch { }
            }
            catch { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } throw; }
        }

        private static void ExtractVerifiedIdentityArtifact(ZipArchive zip, JObject record, string expectedPrefix, string filename, string destination)
        {
            if (record == null) throw new InvalidDataException("Identity archive is missing " + filename + ".");
            string path = (string)record["path"]; long size = (long?)record["size"] ?? -1; string digest = (string)record["sha256"];
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(expectedPrefix, StringComparison.Ordinal) || path.Contains("..") || path.Contains("\\") || size < 0 || size > 32L * 1024 * 1024 || !Regex.IsMatch(digest ?? "", "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("Identity archive contains invalid file metadata.");
            var entry = zip.GetEntry(path); if (entry == null || entry.Length != size || entry.Length > 32L * 1024 * 1024) throw new InvalidDataException("Identity archive is missing or has an invalid artifact: " + filename);
            string target = Path.Combine(destination, filename);
            using (var input = entry.Open()) using (var output = File.Create(target)) input.CopyTo(output);
            if (!HashFile(target).Equals(digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Identity archive failed SHA-256 verification: " + filename);
        }

        private static string ReadEntryText(ZipArchiveEntry entry) { using (var reader = new StreamReader(entry.Open(), Encoding.UTF8)) return reader.ReadToEnd(); }
        private static void WriteZipText(ZipArchiveEntry entry, string text) { using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false))) writer.Write(text); }
        private static string ProfileId(string originalPackage, string targetPackage)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(originalPackage + "\0" + targetPackage))).Replace("-", "").Substring(0, 20).ToLowerInvariant();
        }

        private static string AutomaticBuildRoot => Path.Combine(QuestRenamerSettings.DataRoot, "automatic-installs");
        private static string AutomaticRecordsPath => Path.Combine(AutomaticBuildRoot, "records.json");

        public static async Task<ProcessOutput> InstallAutomaticallyAsync(string source, Action<float, TimeSpan?> progress, Action<string> status, string gameName, CancellationToken token)
        {
            await AutomaticInstallLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                string apk = ResolveApk(source);
                string sourceHash = await Task.Run(() => HashFile(apk), token).ConfigureAwait(false);
                Directory.CreateDirectory(AutomaticBuildRoot);
                var records = LoadAutomaticRecords();
                AutomaticRenameRecord record = records.FirstOrDefault(item => string.Equals(item.SourceSha256, sourceHash, StringComparison.OrdinalIgnoreCase) || string.Equals(item.OutputApkSha256, sourceHash, StringComparison.OrdinalIgnoreCase));
                bool inputIsPreviouslyRenamed = record != null && string.Equals(record.OutputApkSha256, sourceHash, StringComparison.OrdinalIgnoreCase);
                RenamerResult prebuiltResult = null;

                if (record == null)
                {
                    status?.Invoke("Inspecting APK for automatic package renaming..."); progress?.Invoke(0, null);
                    var inspection = await InspectAsync(apk, message => status?.Invoke(message), token).ConfigureAwait(false);
                    prebuiltResult = TryLoadVerifiedRenamerBuild(apk, inspection);
                    if (prebuiltResult != null)
                    {
                        record = new AutomaticRenameRecord { SourceSha256 = sourceHash, OutputApkSha256 = sourceHash, OriginalPackageId = inspection.PackageId, TargetPackageId = inspection.PackageId, OutputFolder = Path.GetDirectoryName(apk) };
                        inputIsPreviouslyRenamed = true;
                        status?.Invoke("Recognized an existing verified Quest APK Renamer build; preserving its package ID.");
                    }
                    else
                    {
                        ProcessOutput packageList = await Task.Run(() => ADB.RunAdbCommandToString("shell pm list packages", true), token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(packageList.Error)) throw new InvalidOperationException("Could not check package-ID collisions on the connected Quest. The original APK was not installed. " + packageList.Error);
                        string installedPackages = packageList.Output ?? "";
                        var collisions = new HashSet<string>(installedPackages.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(line => line.Trim().StartsWith("package:", StringComparison.Ordinal) ? line.Trim().Substring(8) : line.Trim()), StringComparer.OrdinalIgnoreCase);
                        string identities = Path.Combine(QuestRenamerSettings.DataRoot, "identities");
                        string targetPackage = QuestApkRenamerRules.GenerateUniquePackageId(inspection.PackageId, QuestRenamerSettings.Current.DefaultTag, sourceHash,
                            candidate => collisions.Contains(candidate) || Directory.Exists(Path.Combine(identities, candidate)));
                        record = new AutomaticRenameRecord
                        {
                            SourceSha256 = sourceHash,
                            OriginalPackageId = inspection.PackageId,
                            TargetPackageId = targetPackage,
                            OutputFolder = Path.Combine(AutomaticBuildRoot, sourceHash)
                        };
                        records.Add(record);
                        SaveAutomaticRecords(records);
                    }
                }

                token.ThrowIfCancellationRequested();
                RenamerResult result = prebuiltResult;
                if (result == null && !string.IsNullOrWhiteSpace(record.OutputApkSha256) && Directory.Exists(record.OutputFolder))
                {
                    string cachedApk = Path.Combine(record.OutputFolder, record.TargetPackageId + ".apk");
                    if (File.Exists(cachedApk) && (await Task.Run(() => HashFile(cachedApk), token).ConfigureAwait(false)).Equals(record.OutputApkSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        result = LoadAutomaticBuildResult(record, cachedApk);
                        if (inputIsPreviouslyRenamed)
                            status?.Invoke("Recognized previously renamed APK; reusing its saved package ID and build.");
                    }
                }

                if (result == null)
                {
                    if (inputIsPreviouslyRenamed) throw new InvalidDataException("This APK was already renamed, but its verified automatic build cache is missing. Restore the original APK or rebuild the saved automatic result before retrying.");
                    var inspection = await InspectAsync(apk, message => status?.Invoke(message), token).ConfigureAwait(false);
                    if (!string.Equals(inspection.PackageId, record.OriginalPackageId, StringComparison.Ordinal)) throw new InvalidDataException("The APK package ID changed after its automatic rename mapping was saved.");
                    if (Directory.Exists(record.OutputFolder))
                    {
                        EnsureRegularDirectory(record.OutputFolder);
                        if (!IsInside(record.OutputFolder, AutomaticBuildRoot)) throw new InvalidDataException("Automatic build cache path is outside the managed feature directory.");
                        Directory.Delete(record.OutputFolder, true);
                    }
                    status?.Invoke("Building and verifying renamed APK (" + record.OriginalPackageId + " → " + record.TargetPackageId + ")...");
                    result = await BuildAsync(apk, record.TargetPackageId, record.OutputFolder, "", message => status?.Invoke(message),
                        value => progress?.Invoke(Math.Min(70, value * 7 / 10f), null), token, true).ConfigureAwait(false);
                    record.OutputApkSha256 = await Task.Run(() => HashFile(result.ApkPath), token).ConfigureAwait(false);
                    SaveAutomaticRecords(records);
                }

                token.ThrowIfCancellationRequested();
                status?.Invoke("Installing renamed APK " + record.OriginalPackageId + " → " + record.TargetPackageId + "...");
                await InstallAsync(result, message => status?.Invoke(message), token,
                    (value, message) => { progress?.Invoke(70 + value * 0.3f, null); if (!string.IsNullOrWhiteSpace(message)) status?.Invoke(message); }, true).ConfigureAwait(false);
                return new ProcessOutput((string.IsNullOrWhiteSpace(gameName) ? Path.GetFileName(apk) : gameName) + ": Success (" + record.OriginalPackageId + " → " + record.TargetPackageId + ")\n", "");
            }
            finally { AutomaticInstallLock.Release(); }
        }

        private static List<AutomaticRenameRecord> LoadAutomaticRecords()
        {
            if (!File.Exists(AutomaticRecordsPath)) return new List<AutomaticRenameRecord>();
            var records = JsonConvert.DeserializeObject<List<AutomaticRenameRecord>>(File.ReadAllText(AutomaticRecordsPath));
            if (records == null) throw new InvalidDataException("Automatic rename history is invalid; refusing to generate a different package ID for a retry.");
            foreach (var record in records)
            {
                if (record == null || !Regex.IsMatch(record.SourceSha256 ?? "", "^[a-fA-F0-9]{64}$") || !ValidPackageId(record.OriginalPackageId) || !ValidPackageId(record.TargetPackageId))
                    throw new InvalidDataException("Automatic rename history contains an invalid package mapping.");
                string expectedFolder = Path.GetFullPath(Path.Combine(AutomaticBuildRoot, record.SourceSha256));
                if (!Path.GetFullPath(record.OutputFolder ?? "").Equals(expectedFolder, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Automatic rename history points outside its managed build cache.");
                if (!string.IsNullOrEmpty(record.OutputApkSha256) && !Regex.IsMatch(record.OutputApkSha256, "^[a-fA-F0-9]{64}$"))
                    throw new InvalidDataException("Automatic rename history contains an invalid APK checksum.");
            }
            return records;
        }

        private static void SaveAutomaticRecords(List<AutomaticRenameRecord> records)
        {
            Directory.CreateDirectory(AutomaticBuildRoot);
            string temporary = AutomaticRecordsPath + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(records, Formatting.Indented), new UTF8Encoding(false));
            if (File.Exists(AutomaticRecordsPath)) File.Replace(temporary, AutomaticRecordsPath, null);
            else File.Move(temporary, AutomaticRecordsPath);
        }

        private static RenamerResult LoadAutomaticBuildResult(AutomaticRenameRecord record, string apk)
        {
            string obbFolder = Path.Combine(record.OutputFolder, "obb", record.TargetPackageId);
            string dataFolder = Path.Combine(record.OutputFolder, record.TargetPackageId);
            return new RenamerResult
            {
                OutputFolder = record.OutputFolder,
                ApkPath = apk,
                PackageId = record.TargetPackageId,
                Obbs = Directory.Exists(obbFolder) ? SafeFiles(obbFolder, "*").ToList() : new List<string>(),
                ExtraFiles = Directory.Exists(dataFolder) ? SafeFiles(dataFolder, "*").ToList() : new List<string>()
            };
        }

        private static RenamerResult TryLoadVerifiedRenamerBuild(string apk, ApkInspection inspection)
        {
            string folder = Path.GetDirectoryName(apk);
            string reportPath = Path.Combine(folder, "build-report.json");
            if (!File.Exists(reportPath) || (File.GetAttributes(reportPath) & FileAttributes.ReparsePoint) != 0) return null;
            JObject report;
            try { report = JObject.Parse(File.ReadAllText(reportPath)); }
            catch { return null; }
            string target = (string)report["packageId"];
            string checksum = (string)report["apkSha256"];
            if (!ValidPackageId(target) || !string.Equals(target, inspection.PackageId, StringComparison.Ordinal) || !HashFile(apk).Equals(checksum, StringComparison.OrdinalIgnoreCase)) return null;
            var record = new AutomaticRenameRecord { TargetPackageId = target, OutputFolder = folder };
            return LoadAutomaticBuildResult(record, apk);
        }

        public static void RemoveIdentity(string packageId)
        {
            if (!ValidPackageId(packageId)) throw new InvalidDataException("Invalid package ID.");
            string folder = Path.Combine(QuestRenamerSettings.DataRoot, "identities", packageId);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        public static async Task InstallAsync(RenamerResult result, Action<string> log, CancellationToken token, Action<int, string> reportProgress = null, bool skipAutomaticRename = false)
        {
            token.ThrowIfCancellationRequested();
            bool alreadyInstalled = await Task.Run(() => IsPackageInstalled(result.PackageId), token).ConfigureAwait(false);
            string identityRoot = Path.Combine(QuestRenamerSettings.DataRoot, "identities", result.PackageId);
            if (alreadyInstalled)
            {
                await Task.Run(() => EnsureMatchingDeviceIdentity(result.PackageId, identityRoot), token).ConfigureAwait(false);
            }
            else await Task.Run(() => SaveIdentityToDevice(result.PackageId, identityRoot, log), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            reportProgress?.Invoke(0, "Installing APK");
            var install = await ADB.SideloadWithProgressAsync(result.ApkPath, (value, eta) => reportProgress?.Invoke((int)value, "Installing APK"), log, result.PackageId, Path.GetFileNameWithoutExtension(result.ApkPath), token, skipAutomaticRename);
            if (!string.IsNullOrWhiteSpace(install.Error)) throw new InvalidOperationException(install.Error);
            if (!await Task.Run(() => IsPackageInstalled(result.PackageId), token).ConfigureAwait(false)) throw new InvalidOperationException("APK installation could not be verified on the connected Quest.");
            await CopyGameDataAsync(result, log, token, reportProgress).ConfigureAwait(false);
            log("Per-app signing identity is saved and verified on the connected Quest.");
            reportProgress?.Invoke(100, "Install verified");
            if (QuestRenamerSettings.Current.DeleteSourceAfterInstall && !skipAutomaticRename) { try { Directory.Delete(result.OutputFolder, true); } catch (Exception ex) { log("Could not remove output after verified install: " + ex.Message); } }
        }

        public static async Task RetryDataTransfersAsync(RenamerResult result, Action<string> log, CancellationToken token, Action<int, string> reportProgress = null)
        {
            if (!await Task.Run(() => IsPackageInstalled(result.PackageId), token).ConfigureAwait(false)) throw new InvalidOperationException("The renamed app is not installed on the connected Quest.");
            await Task.Run(() => EnsureMatchingDeviceIdentity(result.PackageId, Path.Combine(QuestRenamerSettings.DataRoot, "identities", result.PackageId)), token).ConfigureAwait(false);
            await CopyGameDataAsync(result, log, token, reportProgress).ConfigureAwait(false);
            reportProgress?.Invoke(100, "Game data verified");
        }

        private static bool IsPackageInstalled(string packageId)
        {
            string packages = ADB.RunAdbCommandToString("shell pm list packages " + packageId, true).Output;
            return packages.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Any(line => string.Equals(line.Trim(), "package:" + packageId, StringComparison.Ordinal));
        }

        private static void EnsureMatchingDeviceIdentity(string packageId, string identityRoot)
        {
            string remote = "/sdcard/QAPKR/identities/" + packageId + "/identity.p12";
            string local = Path.Combine(identityRoot, "identity.p12");
            var existing = ADB.RunAdbCommandToString("shell sha256sum " + Quote(remote), true);
            if (!File.Exists(local) || existing.Output.IndexOf(HashFile(local), StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("This package ID is installed, but its matching signing identity is not verified on the connected Quest. The app and its data were left untouched. Restore the original identity or choose another package ID.");
        }

        private static void SaveIdentityToDevice(string packageId, string identityRoot, Action<string> log)
        {
            string remoteDirectory = "/sdcard/QAPKR/identities/" + packageId;
            var mkdir = ADB.RunAdbCommandToString("shell mkdir -p " + Quote(remoteDirectory));
            if (!string.IsNullOrWhiteSpace(mkdir.Error)) throw new InvalidOperationException("The app was not installed because its per-app signing identity could not be prepared on the Quest: " + mkdir.Error);
            foreach (string artifact in new[] { "identity.p12", "identity.json" })
            {
                string local = Path.Combine(identityRoot, artifact); string remote = remoteDirectory + "/" + artifact;
                var push = ADB.RunAdbCommandToString("push " + Quote(local) + " " + Quote(remote));
                if (!string.IsNullOrWhiteSpace(push.Error)) throw new InvalidOperationException("The app was not installed because its per-app signing identity could not be saved to the Quest: " + push.Error);
                var identityHash = ADB.RunAdbCommandToString("shell sha256sum " + Quote(remote), true);
                if (identityHash.Output.IndexOf(HashFile(local), StringComparison.OrdinalIgnoreCase) < 0) throw new InvalidDataException("The app was not installed because its Quest signing identity failed SHA-256 verification.");
            }
            log("Per-app signing identity saved and verified on the connected Quest.");
        }

        private static Task CopyGameDataAsync(RenamerResult result, Action<string> log, CancellationToken token, Action<int, string> reportProgress)
        {
            return Task.Run(() => CopyGameData(result, log, token, reportProgress), token);
        }

        private static void CopyGameData(RenamerResult result, Action<string> log, CancellationToken token, Action<int, string> reportProgress)
        {
            int totalTransfers = result.Obbs.Count + result.ExtraFiles.Count; int completedTransfers = 0;
            foreach (string file in result.Obbs)
            {
                token.ThrowIfCancellationRequested();
                string remoteDirectory = "/sdcard/Android/obb/" + result.PackageId;
                var mkdir = ADB.RunAdbCommandToString("shell mkdir -p " + Quote(remoteDirectory));
                if (!string.IsNullOrWhiteSpace(mkdir.Error)) throw new InvalidOperationException(mkdir.Error);
                string remote = remoteDirectory + "/" + Path.GetFileName(file);
                var push = ADB.RunAdbCommandToString("push " + Quote(file) + " " + Quote(remote));
                if (!string.IsNullOrWhiteSpace(push.Error)) throw new InvalidOperationException(push.Error);
                var verify = ADB.RunAdbCommandToString("shell sha256sum " + Quote(remote), true);
                string expected = HashFile(file); if (verify.Output.IndexOf(expected, StringComparison.OrdinalIgnoreCase) < 0) throw new InvalidDataException("OBB transfer verification failed: " + Path.GetFileName(file));
                log("Verified OBB: " + Path.GetFileName(file));
                completedTransfers++; reportProgress?.Invoke(85 + (totalTransfers == 0 ? 0 : completedTransfers * 10 / totalTransfers), "Transferring OBB data");
            }
            foreach (string file in result.ExtraFiles)
            {
                token.ThrowIfCancellationRequested();
                string relative = file.Substring(Path.Combine(result.OutputFolder, result.PackageId).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Split('/').Any(part => part == "..")) throw new InvalidDataException("Unsafe auxiliary game-data path.");
                string remote = "/sdcard/Android/obb/" + result.PackageId + "/" + relative;
                var mkdir = ADB.RunAdbCommandToString("shell mkdir -p " + Quote(Path.GetDirectoryName(remote).Replace('\\', '/')));
                if (!string.IsNullOrWhiteSpace(mkdir.Error)) throw new InvalidOperationException(mkdir.Error);
                var push = ADB.RunAdbCommandToString("push " + Quote(file) + " " + Quote(remote));
                if (!string.IsNullOrWhiteSpace(push.Error)) throw new InvalidOperationException(push.Error);
                var verify = ADB.RunAdbCommandToString("shell sha256sum " + Quote(remote), true);
                if (verify.Output.IndexOf(HashFile(file), StringComparison.OrdinalIgnoreCase) < 0) throw new InvalidDataException("Game data transfer verification failed: " + relative);
                log("Verified game data: " + relative);
                completedTransfers++; reportProgress?.Invoke(85 + (totalTransfers == 0 ? 0 : completedTransfers * 10 / totalTransfers), "Transferring game data");
            }
            token.ThrowIfCancellationRequested();
        }

        public static string HashFilePublic(string path) => HashFile(path);
    }
}
