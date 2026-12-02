using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal class Updater
    {
        public static string AppName { get; set; }
        public static string Repository { get; set; }

        public static readonly string LocalVersion = "3.5";
        // Pre-release label such as "beta.1"; empty for an official release.
        // A pre-release is offered the official build of the same version once it's published.
        public static readonly string PreRelease = "beta.1";
        public static string DisplayVersion => string.IsNullOrEmpty(PreRelease) ? LocalVersion : $"{LocalVersion}-{PreRelease}";
        public static string currentVersion = string.Empty;
        public static string changelog = string.Empty;

        // The remote "version" file must be a plain dotted version such as "3.5" or "3.5.1"
        private static readonly Regex VersionRegex = new Regex(@"^\d+(\.\d+){1,3}$");
        private static readonly Regex DigestRegex = new Regex(@"^sha256:([0-9a-fA-F]{64})$");

        private static bool IsValidVersion(string version)
        {
            return !string.IsNullOrEmpty(version) && VersionRegex.IsMatch(version);
        }

        // Check if there is a new version of the sideloader
        private static async Task<bool> IsUpdateAvailableAsync()
        {
            using (HttpClient client = new HttpClient())
            {
                try
                {
                    currentVersion = await client.GetStringAsync($"https://raw.githubusercontent.com/{MainForm.repo}/{MainForm.repo_branch}/version");
                    changelog = await client.GetStringAsync($"https://raw.githubusercontent.com/{MainForm.repo}/{MainForm.repo_branch}/changelog.txt");
                    currentVersion = currentVersion.Trim();
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            }

            if (!IsValidVersion(currentVersion))
            {
                _ = Logger.Log($"Ignoring update check: remote version string is not a valid version", LogLevel.WARNING);
                currentVersion = string.Empty;
                return false;
            }

            // Offer the update if the server version is newer, or the same version and this build is a pre-release
            int cmp = CompareVersions(currentVersion, LocalVersion.Trim());
            return cmp > 0 || (cmp == 0 && !string.IsNullOrEmpty(PreRelease));
        }

        // Compares two semantic version strings (e.g., "2.35")
        // returns: 1 if version1 > version2, -1 if version1 < version2, 0 if equal
        private static int CompareVersions(string version1, string version2)
        {
            try
            {
                // Parse versions into parts
                string[] parts1 = version1.Split('.');
                string[] parts2 = version2.Split('.');

                // Compare each part
                int maxLength = Math.Max(parts1.Length, parts2.Length);
                for (int i = 0; i < maxLength; i++)
                {
                    int v1 = i < parts1.Length && int.TryParse(parts1[i], out int p1) ? p1 : 0;
                    int v2 = i < parts2.Length && int.TryParse(parts2[i], out int p2) ? p2 : 0;

                    if (v1 > v2) return 1;
                    if (v1 < v2) return -1;
                }

                return 0; // Versions are equal
            }
            catch
            {
                // Fallback to string comparison if parsing fails
                return string.Compare(version1, version2, StringComparison.Ordinal);
            }
        }

        // Ask the user if they want to update
        public static async Task Update()
        {
            if (await IsUpdateAvailableAsync())
            {
                UpdateForm upForm = new UpdateForm();
                _ = upForm.ShowDialog();
            }
        }

        // Looks up the SHA-256 GitHub publishes for a release asset (assets[].digest, "sha256:<hex>")
        private static string GetReleaseAssetSha256(string tag, string assetName)
        {
            using (WebClient client = new WebClient())
            {
                client.Headers[HttpRequestHeader.UserAgent] = "Rookie-Updater";
                client.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";

                string json = client.DownloadString($"https://api.github.com/repos/{MainForm.repo}/releases/tags/{tag}");
                JArray assets = JObject.Parse(json)["assets"] as JArray;
                if (assets != null)
                {
                    foreach (JToken asset in assets)
                    {
                        if (string.Equals((string)asset["name"], assetName, StringComparison.Ordinal))
                        {
                            Match m = DigestRegex.Match((string)asset["digest"] ?? "");
                            if (m.Success)
                            {
                                return m.Groups[1].Value.ToLowerInvariant();
                            }
                            throw new IntegrityException($"Release {tag} has no SHA-256 digest for {assetName}");
                        }
                    }
                }
                throw new IntegrityException($"Release {tag} has no asset named {assetName}");
            }
        }

        // If the user wants to update
        public static void doUpdate()
        {
            if (!IsValidVersion(currentVersion))
            {
                _ = Logger.Log("Update aborted: invalid version string", LogLevel.ERROR);
                return;
            }

            string tag = $"v{currentVersion}";
            string assetName = $"{AppName}.exe";
            string newExePath = Path.Combine(Application.StartupPath, $"{AppName} v{currentVersion}.exe");
            string tempPath = newExePath + ".tmp";

            try
            {
                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

                string expectedSha256 = GetReleaseAssetSha256(tag, assetName);

                using (WebClient fileClient = new WebClient())
                {
                    string url = $"https://github.com/{MainForm.repo}/releases/download/{tag}/{assetName}";
                    Logger.Log($"Downloading update from {url} to {newExePath}");
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    fileClient.DownloadFile(url, tempPath);
                }

                if (!Integrity.VerifySha256(tempPath, expectedSha256))
                {
                    throw new IntegrityException($"SHA-256 of downloaded {assetName} does not match release {tag}");
                }
                Logger.Log($"Integrity check passed for update {tag}");

                if (File.Exists(newExePath)) File.Delete(newExePath);
                File.Move(tempPath, newExePath);

                ADB.RunAdbCommandToString("kill-server");

                Logger.Log($"Starting {newExePath}");
                Process started = Process.Start(new ProcessStartInfo
                {
                    FileName = newExePath,
                    // The new version deletes this EXE once this process has exited (Program.CleanupOldExecutable)
                    Arguments = ProcessArgs.Join(Program.CleanupOldArg, Application.ExecutablePath),
                    WorkingDirectory = Application.StartupPath,
                    UseShellExecute = true
                });
                if (started == null)
                {
                    throw new InvalidOperationException("The updated executable did not start");
                }

                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                Logger.Log($"Update failed: {ex.Message}", LogLevel.ERROR);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                _ = FlexibleMessageBox.Show(Program.form,
                    $"The update could not be completed:\n{ex.Message}\n\nYou can download the new version manually from https://github.com/{MainForm.repo}/releases",
                    "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}