using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AndroidSideloader
{
    internal static class QuestApkRenamerBootstrapper
    {
        private const string ApktoolSha256 = "dbf930b076c6b9be08d57c449cacefc3bdd6b71ebd59b3066fc0e1f5b14f9423";
        private const string SignerSha256 = "e1299fd6fcf4da527dd53735b56127e8ea922a321128123b9c32d619bba1d835";
        private const string JavaSha256 = "9ba963ee2371874a74185d18bc7bb2ab9407df7683300855ed7606e0662321d0";
        private const string LoaderSha256 = "1f6d43e6b7b82960efdaf6596953272c32022316375ddca1eddc56e15b026ca2";
        private const string ApktoolUrl = "https://github.com/iBotPeaches/Apktool/releases/download/v3.0.3/apktool_3.0.3.jar";
        private const string SignerUrl = "https://github.com/patrickfav/uber-apk-signer/releases/download/v1.3.0/uber-apk-signer-1.3.0.jar";
        private const string JavaUrl = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.12%2B8/OpenJDK21U-jdk_x64_windows_hotspot_21.0.12_8.zip";
        private const string LoaderUrl = "https://raw.githubusercontent.com/veygax/eventhorizon/9ffe7009ae10601bf72ed57455d31ef051495f84/app/src/main/assets/ovrplatform/libovrplatformloader.so";
        private static readonly string DataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RookieSideloader", "QuestApkRenamer");
        internal static string ToolsRoot => Path.Combine(DataRoot, "tools");
        private const string BundleVersion = "Apktool 3.0.3; Uber APK Signer 1.3.0; Eclipse Temurin JDK 21.0.12+8 Windows x64; Event Horizon loader 9ffe7009ae10601bf72ed57455d31ef051495f84";

        internal static void EnsureReady(Action<string> progress, CancellationToken token)
        {
            if (!Environment.Is64BitOperatingSystem) throw new PlatformNotSupportedException("Quest APK Renamer requires 64-bit Windows for its pinned Java runtime.");
            Directory.CreateDirectory(DataRoot);
            if (IsValid(ToolsRoot)) { progress?.Invoke("Quest APK Renamer tools are ready."); return; }

            string work = Path.Combine(DataRoot, "bootstrap-" + Guid.NewGuid().ToString("N"));
            string stage = Path.Combine(DataRoot, "tools-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(stage);
            try
            {
                string apktool = DownloadVerified(ApktoolUrl, "apktool_3.0.3.jar", ApktoolSha256, work, progress, token);
                string signer = DownloadVerified(SignerUrl, "uber-apk-signer-1.3.0.jar", SignerSha256, work, progress, token);
                string javaArchive = DownloadVerified(JavaUrl, "OpenJDK21U-jdk_x64_windows_hotspot_21.0.12_8.zip", JavaSha256, work, progress, token);
                string loader = DownloadVerified(LoaderUrl, "libovrplatformloader.so", LoaderSha256, work, progress, token);
                token.ThrowIfCancellationRequested();
                File.Copy(apktool, Path.Combine(stage, "apktool_3.0.3.jar"));
                File.Copy(signer, Path.Combine(stage, "uber-apk-signer-1.3.0.jar"));
                File.Copy(loader, Path.Combine(stage, "libovrplatformloader.so"));

                progress?.Invoke("Preparing the private Java runtime...");
                string extracted = Path.Combine(work, "jdk");
                Directory.CreateDirectory(extracted);
                ExtractZipSafely(javaArchive, extracted, token);
                string jlink = Directory.GetFiles(extracted, "jlink.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (jlink == null) throw new InvalidDataException("The verified Temurin archive did not contain jlink.exe.");
                string javaRoot = Path.Combine(stage, "java");
                RunJlink(jlink, javaRoot, token);
                if (!File.Exists(Path.Combine(javaRoot, "bin", "java.exe")) || !File.Exists(Path.Combine(javaRoot, "bin", "keytool.exe")))
                    throw new InvalidDataException("The Java runtime preparation did not produce java.exe and keytool.exe.");
                CopyThirdPartyNotices(stage, apktool, signer, extracted);
                File.WriteAllText(Path.Combine(stage, "tool-bundle.txt"), BundleVersion, new UTF8Encoding(false));
                WriteManifest(stage);
                if (!IsValid(stage)) throw new InvalidDataException("Downloaded Quest APK Renamer tools failed final SHA-256 verification.");

                token.ThrowIfCancellationRequested();
                string previous = ToolsRoot + ".previous-" + Guid.NewGuid().ToString("N");
                if (Directory.Exists(ToolsRoot)) Directory.Move(ToolsRoot, previous);
                try { Directory.Move(stage, ToolsRoot); }
                catch { if (Directory.Exists(previous) && !Directory.Exists(ToolsRoot)) Directory.Move(previous, ToolsRoot); throw; }
                if (Directory.Exists(previous)) Directory.Delete(previous, true);
                progress?.Invoke("Quest APK Renamer tools installed and verified.");
            }
            finally
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
        }

        private static string DownloadVerified(string url, string name, string hash, string work, Action<string> progress, CancellationToken token)
        {
            string path = Path.Combine(work, name);
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                string partial = path + ".download";
                try
                {
                    progress?.Invoke("Downloading " + name + " (attempt " + attempt + " of 3)...");
                    if (File.Exists(partial)) File.Delete(partial);
                    using (var client = new WebClient())
                    {
                        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                        client.DownloadFile(url, partial);
                    }
                    if (!HashFile(partial).Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Pinned SHA-256 verification failed for " + name + ".");
                    File.Move(partial, path);
                    return path;
                }
                catch
                {
                    try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                    if (attempt == 3) throw;
                    token.ThrowIfCancellationRequested();
                    Thread.Sleep(1000 * attempt);
                }
            }
            throw new IOException("Unable to download " + name + ".");
        }

        private static void ExtractZipSafely(string archive, string destination, CancellationToken token)
        {
            string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
            using (var zip = ZipFile.OpenRead(archive))
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string target = Path.GetFullPath(Path.Combine(destination, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The verified Java archive contains an unsafe path.");
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var input = entry.Open()) using (var output = File.Create(target)) input.CopyTo(output);
                }
        }

        private static void RunJlink(string jlink, string output, CancellationToken token)
        {
            var start = new System.Diagnostics.ProcessStartInfo { FileName = jlink, Arguments = "--add-modules ALL-MODULE-PATH --strip-debug --no-header-files --no-man-pages --compress=2 --output \"" + output + "\"", UseShellExecute = false, CreateNoWindow = true };
            using (var process = System.Diagnostics.Process.Start(start))
            {
                try { while (!process.WaitForExit(250)) token.ThrowIfCancellationRequested(); }
                catch { try { process.Kill(); } catch { } throw; }
                if (process.ExitCode != 0) throw new InvalidOperationException("Java runtime preparation failed with exit code " + process.ExitCode + ".");
            }
        }

        private static void CopyThirdPartyNotices(string stage, string apktool, string signer, string extractedJdk)
        {
            string licenses = Path.Combine(stage, "licenses"); Directory.CreateDirectory(licenses);
            ExtractLicenses(apktool, Path.Combine(licenses, "Apktool"));
            ExtractLicenses(signer, Path.Combine(licenses, "Uber-APK-Signer"));
            string jdkLegal = Directory.GetDirectories(extractedJdk, "legal", SearchOption.AllDirectories).FirstOrDefault();
            if (jdkLegal != null) CopyDirectory(jdkLegal, Path.Combine(licenses, "Eclipse-Temurin"));
            var resource = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("QuestApkRenamer.NOTICES.txt", StringComparison.OrdinalIgnoreCase));
            if (resource != null) using (var input = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)) using (var output = File.Create(Path.Combine(stage, "THIRD-PARTY-NOTICES.txt"))) input.CopyTo(output);
        }

        private static void ExtractLicenses(string jar, string destination)
        {
            Directory.CreateDirectory(destination);
            using (var zip = ZipFile.OpenRead(jar))
                foreach (var entry in zip.Entries.Where(e => System.Text.RegularExpressions.Regex.IsMatch(e.FullName, "(^|/)META-INF/(LICENSE|NOTICE)(\\.[^/]*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                {
                    string file = Path.Combine(destination, Path.GetFileName(entry.FullName));
                    if (Path.GetFileName(entry.FullName).Length == 0) continue;
                    using (var input = entry.Open()) using (var output = File.Create(file)) input.CopyTo(output);
                }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(destination, dir.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar)));
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) File.Copy(file, Path.Combine(destination, file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar)), true);
        }

        private static void WriteManifest(string root)
        {
            string manifest = Path.Combine(root, "bundle-manifest.sha256");
            var lines = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(p => !p.Equals(manifest, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Select(p => HashFile(p) + "\t" + p.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar).Replace('\\', '/'));
            File.WriteAllLines(manifest, lines, Encoding.ASCII);
        }

        private static bool IsValid(string root)
        {
            try
            {
                string version = Path.Combine(root, "tool-bundle.txt"), manifest = Path.Combine(root, "bundle-manifest.sha256");
                if (!File.Exists(version) || !File.Exists(manifest) || File.ReadAllText(version).Trim() != BundleVersion) return false;
                foreach (string line in File.ReadAllLines(manifest))
                {
                    string[] fields = line.Split('\t'); if (fields.Length != 2 || !HashFile(Path.Combine(root, fields[1].Replace('/', Path.DirectorySeparatorChar))).Equals(fields[0], StringComparison.OrdinalIgnoreCase)) return false;
                }
                return HashFile(Path.Combine(root, "apktool_3.0.3.jar")).Equals(ApktoolSha256, StringComparison.OrdinalIgnoreCase)
                    && HashFile(Path.Combine(root, "uber-apk-signer-1.3.0.jar")).Equals(SignerSha256, StringComparison.OrdinalIgnoreCase)
                    && HashFile(Path.Combine(root, "libovrplatformloader.so")).Equals(LoaderSha256, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(root, "java", "bin", "java.exe")) && File.Exists(Path.Combine(root, "java", "bin", "keytool.exe"));
            }
            catch { return false; }
        }

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create()) using (var stream = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}
