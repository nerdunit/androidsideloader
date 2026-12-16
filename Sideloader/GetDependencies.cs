using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal class GetDependencies
    {
        // Download required dependencies
        public static void downloadFiles()
        {
            // Initialize DNS helper early to detect and configure fallback if needed
            DnsHelper.Initialize();

            WebClient client = new WebClient();
            ServicePointManager.Expect100Continue = true;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
            var currentAccessedWebsite = "";
            try
            {
                if (!File.Exists("Sideloader Launcher.exe"))
                {
                    currentAccessedWebsite = "github";
                    _ = Logger.Log($"Missing 'Sideloader Launcher.exe'. Attempting to download from {currentAccessedWebsite}");
                    DownloadVerified(client, $"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/Sideloader%20Launcher.exe", "Sideloader Launcher.exe", "Sideloader Launcher.exe");
                    _ = Logger.Log($"'Sideloader Launcher.exe' download successful");
                }

                if (!File.Exists("Rookie Offline.cmd"))
                {
                    currentAccessedWebsite = "github";
                    _ = Logger.Log($"Missing 'Rookie Offline.cmd'. Attempting to download from {currentAccessedWebsite}");
                    DownloadFileWithDnsFallback(client, $"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/Rookie%20Offline.cmd", "Rookie Offline.cmd");
                    _ = Logger.Log($"'Rookie Offline.cmd' download successful");
                }

                if (!File.Exists("CleanupInstall.cmd"))
                {
                    currentAccessedWebsite = "github";
                    _ = Logger.Log($"Missing 'CleanupInstall.cmd'. Attempting to download from {currentAccessedWebsite}");
                    DownloadFileWithDnsFallback(client, $"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/CleanupInstall.cmd", "CleanupInstall.cmd");
                    _ = Logger.Log($"'CleanupInstall.cmd' download successful");
                }
            }
            catch (Exception ex)
            {
                _ = FlexibleMessageBox.Show(Program.form, $"You are unable to access raw.githubusercontent.com with the Exception:\n{ex.Message}\n\nSome files may be missing (Offline/Cleanup Script, Launcher)");
            }

            string adbPath = Path.Combine(Environment.CurrentDirectory, "platform-tools", "adb.exe");
            string platformToolsDir = Path.Combine(Environment.CurrentDirectory, "platform-tools");

            try
            {
                if (!File.Exists(adbPath)) //if adb is not updated, download and auto extract
                {
                    if (!Directory.Exists(platformToolsDir))
                    {
                        _ = Directory.CreateDirectory(platformToolsDir);
                    }

                    currentAccessedWebsite = "github";
                    _ = Logger.Log($"Missing adb within {platformToolsDir}. Attempting to download from {currentAccessedWebsite}");
                    string depsArchive = Path.Combine(Environment.CurrentDirectory, "dependencies.7z");
                    try
                    {
                        DownloadVerified(client, $"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/dependencies.7z", depsArchive, "dependencies.7z");
                        Utilities.Zip.ExtractFile(depsArchive, platformToolsDir);
                    }
                    finally
                    {
                        try { if (File.Exists(depsArchive)) File.Delete(depsArchive); } catch { }
                    }
                    _ = Logger.Log($"adb download successful");
                }
            }
            catch (Exception ex)
            {
                _ = FlexibleMessageBox.Show(Program.form, $"You are unable to access raw.githubusercontent.com page with the Exception:\n{ex.Message}\n\nSome files may be missing (ADB)");
                _ = FlexibleMessageBox.Show(Program.form, "ADB was unable to be downloaded\nRookie will now close.");
                Application.Exit();
            }

            string wantedRcloneVersion = "1.76.0";
            bool rcloneSuccess = false;

            rcloneSuccess = downloadRclone(wantedRcloneVersion, false);
            if (!rcloneSuccess)
            {
                rcloneSuccess = downloadRclone(wantedRcloneVersion, true);
            }
            if (!rcloneSuccess)
            {
                _ = Logger.Log($"Unable to download rclone", LogLevel.ERROR);
                _ = FlexibleMessageBox.Show(Program.form, "Rclone was unable to be downloaded\nRookie will now close, please use Offline Mode for manual sideloading if needed");
                Application.Exit();
            }

            // Download WebView2 runtime if needed
            downloadWebView2Runtime();

            // Prepare pinned Quest APK Renamer tools in the user's data directory.
            // Startup runs this method on a worker thread; Renamer use remains offline-ready after setup.
            try
            {
                QuestApkRenamerBootstrapper.EnsureReady(message => _ = Logger.Log(message), System.Threading.CancellationToken.None);
            }
            catch (Exception ex)
            {
                _ = Logger.Log("Quest APK Renamer first-launch setup failed: " + ex, LogLevel.ERROR);
                _ = FlexibleMessageBox.Show(Program.form,
                    "Quest APK Renamer setup could not finish. Rookie will continue to start, but APK rewriting will remain unavailable until setup succeeds.\n\n" + ex.Message,
                    "Quest APK Renamer setup");
            }
        }

        // Downloads a file using the DNS fallback proxy if active
        public static void DownloadFileWithDnsFallback(WebClient client, string url, string localPath)
        {
            try
            {
                // Use DNS fallback proxy if active
                if (DnsHelper.UseFallbackDns && !string.IsNullOrEmpty(DnsHelper.ProxyUrl))
                {
                    client.Proxy = new WebProxy(DnsHelper.ProxyUrl);
                }

                client.DownloadFile(url, localPath);
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Download failed for {url}: {ex.Message}", LogLevel.ERROR);
                throw;
            }
            finally
            {
                // Reset proxy to avoid affecting other operations
                client.Proxy = null;
            }
        }

        // Overload that creates its own WebClient for convenience
        public static void DownloadFileWithDnsFallback(string url, string localPath)
        {
            using (var client = new WebClient())
            {
                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
                DownloadFileWithDnsFallback(client, url, localPath);
            }
        }

        // Downloads to "<localPath>.tmp", checks it against the SHA-256 pinned for remoteFileName,
        // then moves it into place. Throws (and leaves nothing behind) if the check fails.
        public static void DownloadVerified(WebClient client, string url, string localPath, string remoteFileName)
        {
            string tempPath = localPath + ".tmp";
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
                DownloadFileWithDnsFallback(client, url, tempPath);
                Integrity.VerifyPinnedOrDelete(tempPath, remoteFileName);

                if (File.Exists(localPath)) File.Delete(localPath);
                File.Move(tempPath, localPath);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        public static void DownloadVerified(string url, string localPath, string remoteFileName)
        {
            using (var client = new WebClient())
            {
                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
                DownloadVerified(client, url, localPath, remoteFileName);
            }
        }

        private static readonly object DeviceAaptLock = new object();
        // Set after a failed download, so it isn't retried (and logged) for every unknown app this session
        private static bool _deviceAaptDownloadFailed;

        // Returns the local path of the arm64 aapt that runs on the headset, downloading it on first use.
        // Returns null if it can't be had. Not run at startup; blocks on network I/O, so never call on the UI thread.
        public static string EnsureDeviceAapt()
        {
            const string remoteName = "aapt-arm64";
            string localPath = Path.Combine(Environment.CurrentDirectory, "platform-tools", remoteName);

            lock (DeviceAaptLock)
            {
                try
                {
                    if (File.Exists(localPath))
                    {
                        if (Integrity.VerifySha256(localPath, Integrity.GetPinnedSha256(remoteName)))
                        {
                            return localPath;
                        }
                        _ = Logger.Log($"'{remoteName}' does not match its pinned hash; downloading it again", LogLevel.WARNING);
                        File.Delete(localPath);
                    }

                    if (_deviceAaptDownloadFailed)
                    {
                        return null;
                    }

                    _ = Directory.CreateDirectory(Path.GetDirectoryName(localPath));
                    _ = Logger.Log($"Missing '{remoteName}'. Attempting to download from github");
                    DownloadVerified($"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/dep/{remoteName}", localPath, remoteName);
                    _ = Logger.Log($"'{remoteName}' download successful");
                    return localPath;
                }
                catch (Exception ex)
                {
                    _deviceAaptDownloadFailed = true;
                    _ = Logger.Log($"Unable to get '{remoteName}' (not retrying this session): {ex.Message}", LogLevel.WARNING);
                    return null;
                }
            }
        }

        // Creates an empty, uniquely named staging folder under %TEMP% for extracting downloads
        private static string CreateStagingDirectory(string purpose)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"rookie-{purpose}-{Guid.NewGuid():N}");
            _ = Directory.CreateDirectory(dir);
            return dir;
        }

        // Downloads WebView2 runtime if not present
        private static void downloadWebView2Runtime()
        {
            string runtimesPath = Path.Combine(Environment.CurrentDirectory, "runtimes");
            string webView2LoaderArm64 = Path.Combine(runtimesPath, "win-arm64", "native", "WebView2Loader.dll");
            string webView2LoaderX86 = Path.Combine(runtimesPath, "win-x86", "native", "WebView2Loader.dll");
            string webView2LoaderX64 = Path.Combine(runtimesPath, "win-x64", "native", "WebView2Loader.dll");

            bool runtimeExists = File.Exists(webView2LoaderX86) || File.Exists(webView2LoaderX64) || File.Exists(webView2LoaderArm64);

            if (!runtimeExists)
            {
                string archivePath = Path.Combine(Environment.CurrentDirectory, "runtimes.7z");
                string stagingDir = null;

                try
                {
                    _ = Logger.Log("Missing WebView2 runtime. Attempting to download...");

                    // Clean up any leftover archive from a previous failed attempt
                    try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }

                    DownloadVerified(
                        $"https://github.com/{MainForm.repo}/raw/{MainForm.dependency_branch}/runtimes.7z",
                        archivePath,
                        "runtimes.7z");

                    // Extract into a staging folder and copy only the loader DLLs we expect
                    _ = Logger.Log("Extracting WebView2 runtime...");
                    stagingDir = CreateStagingDirectory("runtimes");
                    Utilities.Zip.ExtractFile(archivePath, stagingDir);

                    foreach (string rid in new[] { "win-arm64", "win-x64", "win-x86" })
                    {
                        string relative = Path.Combine("runtimes", rid, "native", "WebView2Loader.dll");
                        string source = Path.Combine(stagingDir, relative);
                        string dest = Path.Combine(Environment.CurrentDirectory, relative);
                        if (!File.Exists(source))
                        {
                            _ = Logger.Log($"runtimes.7z is missing {relative}", LogLevel.ERROR);
                            continue;
                        }
                        _ = Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        File.Copy(source, dest, true);
                    }

                    // Verify extraction actually produced the expected DLLs
                    bool extractionOk = File.Exists(webView2LoaderX86) && File.Exists(webView2LoaderX64) && File.Exists(webView2LoaderArm64);
                    if (extractionOk)
                    {
                        _ = Logger.Log("WebView2 runtime download successful");
                    }
                    else
                    {
                        _ = Logger.Log("Extraction completed but WebView2Loader.dll not found — archive may be corrupt", LogLevel.ERROR);
                    }
                }
                catch (Exception ex)
                {
                    _ = Logger.Log($"Failed to download WebView2 runtime: {ex.Message}", LogLevel.ERROR);
                }
                finally
                {
                    // Always clean up so a corrupt download is never left behind
                    try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
                    if (stagingDir != null) FileSystemUtilities.TryDeleteDirectory(stagingDir);
                }
            }
        }

        public static bool downloadRclone(string wantedRcloneVersion, bool useFallback = false)
        {
            try
            {
                bool updateRclone = false;
                string currentRcloneVersion = "0.0.0";

                WebClient client = new WebClient();
                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

                _ = Logger.Log($"Checking for Local rclone...");
                string dirRclone = Path.Combine(Environment.CurrentDirectory, "rclone");
                string pathToRclone = Path.Combine(dirRclone, "rclone.exe");
                if (File.Exists(pathToRclone))
                {
                    var versionInfo = FileVersionInfo.GetVersionInfo(pathToRclone);
                    currentRcloneVersion = versionInfo.ProductVersion;
                    Logger.Log($"Current RCLONE Version {currentRcloneVersion}");
                    if (!MainForm.noRcloneUpdating)
                    {
                        if (currentRcloneVersion != wantedRcloneVersion)
                        {
                            updateRclone = true;
                            _ = Logger.Log($"RCLONE Version does not match ({currentRcloneVersion})! Downloading required version ({wantedRcloneVersion})");
                        }
                    }
                }
                else
                {
                    updateRclone = true;
                    _ = Logger.Log($"RCLONE exe does not exist, attempting to download");
                }

                if (!Directory.Exists(dirRclone))
                {
                    updateRclone = true;
                    _ = Logger.Log($"Missing RCLONE Folder, attempting to download");

                    Directory.CreateDirectory(dirRclone);
                }

                if (updateRclone == true)
                {
                    // Only rclone.exe is replaced, so download.config and other files in the folder are left untouched
                    string architecture = Environment.Is64BitOperatingSystem ? "amd64" : "386";
                    string zipName = $"rclone-v{wantedRcloneVersion}-windows-{architecture}.zip";
                    string url = $"https://downloads.rclone.org/v{wantedRcloneVersion}/{zipName}";
                    if (useFallback == true)
                    {
                        _ = Logger.Log($"Using git fallback for rclone download");
                        url = $"https://raw.githubusercontent.com/{MainForm.repo}/{MainForm.dependency_branch}/dep/{zipName}";
                    }
                    _ = Logger.Log($"Downloading rclone from {url}");

                    string rcloneZip = Path.Combine(Environment.CurrentDirectory, "rclone.zip");
                    string stagingDir = null;
                    try
                    {
                        _ = Logger.Log("Begin download rclone");
                        DownloadVerified(client, url, rcloneZip, zipName);
                        _ = Logger.Log("Complete download rclone");

                        // Extract into a staging folder and copy only rclone.exe
                        stagingDir = CreateStagingDirectory("rclone");
                        _ = Logger.Log($"Extract {rcloneZip}");
                        Utilities.Zip.ExtractFile(rcloneZip, stagingDir);

                        string extractedExe = Path.Combine(stagingDir, $"rclone-v{wantedRcloneVersion}-windows-{architecture}", "rclone.exe");
                        if (!File.Exists(extractedExe))
                        {
                            throw new FileNotFoundException("rclone.exe not found in downloaded archive", extractedExe);
                        }
                        _ = Logger.Log("rclone extracted. Copying rclone.exe");
                        File.Copy(extractedExe, pathToRclone, true);
                    }
                    finally
                    {
                        try { if (File.Exists(rcloneZip)) File.Delete(rcloneZip); } catch { }
                        if (stagingDir != null) FileSystemUtilities.TryDeleteDirectory(stagingDir);
                    }

                    _ = Logger.Log($"rclone download successful");
                }

                return true;
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Unable to download rclone: {ex}", LogLevel.ERROR);
                return false;
            }
        }
    }
}
