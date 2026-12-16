using AdvancedSharpAdbClient;
using AdvancedSharpAdbClient.DeviceCommands;
using AdvancedSharpAdbClient.Models;
using AdvancedSharpAdbClient.Receivers;
using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal class ADB
    {
        private static readonly SettingsManager settings = SettingsManager.Instance;
        private static CancellationTokenSource _automaticRenameCancellation;
        public static string adbFolderPath = Path.Combine(Environment.CurrentDirectory, "platform-tools");
        public static string adbFilePath = Path.Combine(adbFolderPath, "adb.exe");
        public static string DeviceID = "";
        public static string package = "";
        public static bool wirelessadbON;

        // AdbClient for direct protocol communication
        private static AdbClient _adbClient;
        private static DeviceData _currentDevice;

        // Gets or initializes the AdbClient instance
        private static AdbClient GetAdbClient()
        {
            if (_adbClient == null)
            {
                // Ensure ADB server is started
                if (!AdbServer.Instance.GetStatus().IsRunning)
                {
                    var server = new AdbServer();
                    var result = server.StartServer(adbFilePath, false);
                    Logger.Log($"ADB server start result: {result}");
                }

                _adbClient = new AdbClient();
            }
            return _adbClient;
        }

        // Gets the current device for AdbClient operations
        private static DeviceData GetCurrentDevice()
        {
            var client = GetAdbClient();
            var devices = client.GetDevices();

            if (devices == null || !devices.Any())
            {
                Logger.Log("No devices found via AdbClient", LogLevel.WARNING);
                return default;
            }

            // If DeviceID is set, find that specific device
            if (!string.IsNullOrEmpty(DeviceID) && DeviceID.Length > 1)
            {
                var device = devices.FirstOrDefault(d => d.Serial == DeviceID || d.Serial.StartsWith(DeviceID));
                if (device.Serial != null)
                {
                    _currentDevice = device;
                    return device;
                }
            }

            // Otherwise return the first available device
            _currentDevice = devices.First();
            return _currentDevice;
        }

        /// <summary>
        /// Parses a command line such as <c>adb shell pm list packages</c> into adb arguments.
        /// The first token must be exactly "adb" and is removed.
        /// Shell operators such as | and &amp; are kept: the arguments go straight to adb.exe, never
        /// through cmd.exe, so they only take effect in the device shell for "adb shell".
        /// </summary>
        public static bool ParseAdbCommandLine(string line, out List<string> args, out string error)
        {
            args = null;
            error = null;

            if (string.IsNullOrWhiteSpace(line))
            {
                error = "The command is empty.";
                return false;
            }

            if (line.Any(c => c != '\t' && char.IsControl(c)))
            {
                error = "The command contains control characters.";
                return false;
            }

            List<string> tokens = ProcessArgs.Split(line.Trim());
            if (tokens.Count == 0 || !string.Equals(tokens[0], "adb", StringComparison.OrdinalIgnoreCase))
            {
                error = "Start your command with \"adb\" (e.g. adb shell pm list packages).";
                return false;
            }

            tokens.RemoveAt(0);
            if (tokens.Count == 0)
            {
                error = "No adb command was given after \"adb\".";
                return false;
            }

            args = tokens;
            return true;
        }

        /// <summary>
        /// Runs adb.exe directly with the given arguments, each quoted separately.
        /// Adds -s for the selected device.
        /// </summary>
        public static ProcessOutput RunAdbArgs(IList<string> args, string workingDir = null, bool suppressLogging = false, int timeoutMs = DefaultTimeout)
        {
            return RunAdbProcess(ProcessArgs.Join(args), workingDir, suppressLogging, out _, timeoutMs);
        }

        public static ProcessOutput RunAdbCommandToString(string command, bool suppressLogging = false, int timeoutMs = DefaultTimeout)
        {
            return RunAdbProcess(command, null, suppressLogging, out _, timeoutMs);
        }

        // timeoutMs values for the Run* methods: DefaultTimeout picks one from the adb subcommand
        // (see GetDefaultTimeoutMs); NoTimeout waits as long as the command runs.
        public const int DefaultTimeout = 0;
        public const int NoTimeout = -1;

        private const int ConnectTimeoutMs = 5000;
        private const int CommandTimeoutMs = 60000;

        // Subcommands that move files or wait on the user or device and may run for a long time.
        // They are never killed by a timeout.
        private static readonly HashSet<string> UntimedSubcommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "push", "pull", "install", "install-multiple", "install-multi-package", "uninstall",
            "sideload", "backup", "restore", "logcat", "bugreport"
        };

        // The adb subcommand of a command line (e.g. "shell" for "-s X shell ls"), skipping global options.
        internal static string GetAdbSubcommand(string command)
        {
            List<string> tokens = ProcessArgs.Split(command ?? string.Empty);
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (token == "-s" || token == "-H" || token == "-P" || token == "-t" || token == "-L")
                {
                    i++; // skip the option's value
                    continue;
                }
                if (token.StartsWith("-"))
                {
                    continue;
                }
                return token.ToLowerInvariant();
            }
            return string.Empty;
        }

        // The timeout for a command when the caller doesn't give one: 5 s for connect/disconnect,
        // none for transfers, installs, backups and wait-for-*, 60 s for everything else (shell included).
        internal static int GetDefaultTimeoutMs(string command)
        {
            string subcommand = GetAdbSubcommand(command);
            if (subcommand == "connect" || subcommand == "disconnect")
            {
                return ConnectTimeoutMs;
            }
            if (UntimedSubcommands.Contains(subcommand) || subcommand.StartsWith("wait-for-"))
            {
                return NoTimeout;
            }
            return CommandTimeoutMs;
        }

        // Quotes a value for the device's sh: single quotes, with ' written as '\''.
        public static string ShellQuote(string value)
        {
            return "'" + value.Replace("'", "'\\''") + "'";
        }

        /// <summary>
        /// True if packageName is a valid Android package name and may be put into an adb command.
        /// Otherwise logs that <paramref name="action"/> was refused and returns false.
        /// </summary>
        public static bool CheckPackageName(string packageName, string action)
        {
            if (SafePaths.IsValidPackageName(packageName))
            {
                return true;
            }
            _ = Logger.Log($"Refused to {action}: '{packageName}' is not a valid package name.", LogLevel.WARNING);
            return false;
        }

        // True if "adb devices" output lists at least one device whose state is exactly "device"
        // (not unauthorized, offline, etc.).
        internal static bool HasOnlineDevice(string devicesOutput)
        {
            foreach (string rawLine in (devicesOutput ?? string.Empty).Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*"))
                {
                    continue;
                }
                string[] parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1] == "device")
                {
                    return true;
                }
            }
            return false;
        }

        // True if adb's output says the server is (re)starting, when "adb devices" can briefly list nothing.
        internal static bool IsDaemonRestarting(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }
            string[] markers =
            {
                "daemon not running", "daemon started", "starting now",
                "doesn't match this client", "cannot connect to daemon"
            };
            return markers.Any(m => text.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>
        /// Runs "adb devices", retrying while the adb server restarts (e.g. a different-version adb
        /// elsewhere bounced it), so a restart doesn't read as a disconnect. Returns at once when the
        /// server is up, device or not. Blocks; call off the UI thread.
        /// </summary>
        public static ProcessOutput GetDevicesResilient(bool suppressLogging = false)
        {
            const int maxAttempts = 4;
            const int delayMs = 600;

            ProcessOutput result = new ProcessOutput("", "");
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                result = RunAdbArgs(new[] { "devices" }, suppressLogging: suppressLogging);
                if (HasOnlineDevice(result.Output) || !IsDaemonRestarting(result.Output + result.Error))
                {
                    return result;
                }
                if (attempt < maxAttempts - 1)
                {
                    _ = Logger.Log($"adb server is restarting; listing devices again ({attempt + 2}/{maxAttempts})");
                    System.Threading.Thread.Sleep(delayMs);
                }
            }
            return result;
        }

        // True if packageName is exactly one of the installed packages from the last list (not a substring of one).
        public static bool IsPackageInstalled(string packageName)
        {
            if (string.IsNullOrEmpty(packageName) || string.IsNullOrEmpty(settings.InstalledApps))
            {
                return false;
            }
            return settings.InstalledApps
                .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(p => string.Equals(p.Trim(), packageName, StringComparison.Ordinal));
        }

        public const string OsUpdaterPackage = "com.oculus.updater";

        /// <summary>
        /// Reads whether the headset's OS updater package is disabled: true if disabled, false if enabled,
        /// null if unknown (no device, or adb failed). Blocks on adb; never call it on the UI thread.
        /// </summary>
        public static bool? AreOsUpdatesDisabled()
        {
            ProcessOutput result = RunAdbProcess("shell pm list packages -d", null, true, out int exitCode);
            if (exitCode != 0)
            {
                return null;
            }
            return result.Output
                .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(line => string.Equals(line.Trim(), "package:" + OsUpdaterPackage, StringComparison.Ordinal));
        }

        private const string DeviceAaptPath = "/data/local/tmp/rookie-aapt";
        private static readonly object DeviceAaptLock = new object();
        // Device serials whose copy of rookie-aapt was checked against the pin this session
        private static readonly HashSet<string> DeviceAaptReady = new HashSet<string>(StringComparer.Ordinal);
        private static readonly System.Text.RegularExpressions.Regex InstalledApkPathRegex =
            new System.Text.RegularExpressions.Regex(@"^/data/app/[A-Za-z0-9._=+~/-]+\.apk$");

        /// <summary>
        /// Reads an installed app's label by running aapt on the headset, so the APK never leaves the device.
        /// Returns the label, an empty string if aapt ran but the APK has no label, or null if aapt could
        /// not be run there (the caller then falls back to pulling the APK). Blocks on adb and possibly
        /// on network I/O; never call it on the UI thread.
        /// </summary>
        public static string GetInstalledApkLabel(string packageName)
        {
            if (!CheckPackageName(packageName, "read the app label of"))
            {
                return null;
            }

            try
            {
                string serial = CurrentSerial();
                if (serial == null || !EnsureDeviceAapt(serial))
                {
                    return null;
                }

                string apkPath = GetBaseApkPath(packageName);
                if (apkPath == null)
                {
                    _ = Logger.Log($"No usable APK path for {packageName} from pm path", LogLevel.WARNING);
                    return null;
                }

                ProcessOutput badging = RunAdbProcess(
                    ProcessArgs.Join(new[] { "shell", DeviceAaptPath + " dump badging " + ShellQuote(apkPath) }),
                    null, false, out int exitCode);
                if (!badging.Output.Contains("package: name="))
                {
                    _ = Logger.Log($"aapt on the device gave no badging for {packageName} (exit {exitCode})", LogLevel.WARNING);
                    // It may have been deleted or replaced since it was checked: check it again next time
                    lock (DeviceAaptLock)
                    {
                        _ = DeviceAaptReady.Remove(serial);
                    }
                    return null;
                }
                return GeneralUtilities.ParseApkLabel(badging.Output);
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Reading the label of {packageName} on the device failed: {ex.Message}", LogLevel.WARNING);
                return null;
            }
        }

        // Serial of the device adb commands go to, or null if there is none.
        private static string CurrentSerial()
        {
            if (DeviceID.Length > 1)
            {
                return DeviceID;
            }
            string serial = RunAdbProcess("get-serialno", null, true, out int exitCode).Output.Trim();
            return exitCode == 0 && serial.Length > 0 && serial != "unknown" ? serial : null;
        }

        // Makes sure the pinned aapt is at DeviceAaptPath on the device and executable. Checked once per serial per session.
        private static bool EnsureDeviceAapt(string serial)
        {
            lock (DeviceAaptLock)
            {
                if (DeviceAaptReady.Contains(serial))
                {
                    return true;
                }

                string localAapt = GetDependencies.EnsureDeviceAapt();
                if (localAapt == null)
                {
                    return false;
                }
                string pin = Integrity.GetPinnedSha256("aapt-arm64");
                // A missing file is expected on a fresh device, so don't log sha256sum's complaint as an error
                string hashCommand = "sha256sum " + ShellQuote(DeviceAaptPath) + " 2>/dev/null";

                string remoteHash = RunAdbProcess(ProcessArgs.Join(new[] { "shell", hashCommand }), null, true, out _).Output;
                if (!remoteHash.TrimStart().StartsWith(pin + " ", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Logger.Log("Copying aapt to the device for reading app labels");
                    ProcessOutput push = PushFile(localAapt, DeviceAaptPath);
                    if (push.Error.Contains("Could not"))
                    {
                        _ = Logger.Log($"Could not copy aapt to the device: {push.Error.Trim()}", LogLevel.WARNING);
                        return false;
                    }
                }

                _ = RunAdbProcess(ProcessArgs.Join(new[] { "shell", "chmod 755 " + ShellQuote(DeviceAaptPath) }), null, true, out int chmodExit);
                remoteHash = RunAdbProcess(ProcessArgs.Join(new[] { "shell", hashCommand }), null, true, out _).Output;
                if (chmodExit != 0 || !remoteHash.TrimStart().StartsWith(pin + " ", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Logger.Log("aapt on the device does not match its pinned hash", LogLevel.WARNING);
                    return false;
                }

                _ = DeviceAaptReady.Add(serial);
                return true;
            }
        }

        // The installed base.apk of a package from "pm path" (or its only APK), or null if none is usable.
        private static string GetBaseApkPath(string packageName)
        {
            string output = RunAdbProcess(ProcessArgs.Join(new[] { "shell", "pm path " + packageName }), null, false, out _).Output;
            List<string> paths = output
                .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("package:", StringComparison.Ordinal))
                .Select(l => l.Substring("package:".Length))
                .ToList();

            string path = paths.FirstOrDefault(p => p.EndsWith("/base.apk", StringComparison.Ordinal))
                ?? (paths.Count == 1 ? paths[0] : null);
            return path != null && InstalledApkPathRegex.IsMatch(path) && !path.Contains("/../") ? path : null;
        }

        // The folder part of a device path ("/sdcard/a/b.txt" -> "/sdcard/a").
        private static string RemoteParent(string remotePath)
        {
            string trimmed = remotePath.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return slash > 0 ? trimmed.Substring(0, slash) : "/";
        }

        // Runs "adb shell mkdir -p <remoteDir>". Returns false if adb or mkdir failed.
        private static bool MakeRemoteDir(string remoteDir, bool suppressLogging, ref ProcessOutput output)
        {
            output += RunAdbProcess(ProcessArgs.Join(new[] { "shell", "mkdir -p " + ShellQuote(remoteDir) }), null, suppressLogging, out int exitCode);
            if (exitCode != 0)
            {
                output += new ProcessOutput("", $"Could not create {remoteDir} on the device.\n");
                return false;
            }
            return true;
        }

        // True if remotePath is an existing folder on the device.
        public static bool RemoteDirectoryExists(string remotePath)
        {
            ProcessOutput result = RunAdbProcess(ProcessArgs.Join(new[] { "shell", $"[ -d {ShellQuote(remotePath)} ] && echo yes" }), null, true, out _);
            return result.Output.Trim() == "yes";
        }

        /// <summary>
        /// Pushes one file to the device: creates the remote file's folder with mkdir -p first,
        /// then pushes the file itself. remoteFile is the full path of the file on the device.
        /// </summary>
        public static ProcessOutput PushFile(string localFile, string remoteFile, bool suppressLogging = false)
        {
            ProcessOutput output = new ProcessOutput();
            if (!File.Exists(localFile))
            {
                return new ProcessOutput("", $"{localFile} not found, nothing pushed.\n");
            }

            if (!MakeRemoteDir(RemoteParent(remoteFile), suppressLogging, ref output))
            {
                return output;
            }

            output += RunAdbProcess(ProcessArgs.Join(new[] { "push", localFile, remoteFile }), null, suppressLogging, out int exitCode);
            if (exitCode != 0)
            {
                output += new ProcessOutput("", $"Could not push {Path.GetFileName(localFile)} to {remoteFile}.\n");
            }
            return output;
        }

        /// <summary>
        /// Copies a folder's contents to remoteDir on the device, never pushing the folder whole
        /// (that fails on the Quest 3). Every remote folder, empty ones included, is created with
        /// mkdir -p first, then each file is pushed on its own. remoteDir is the folder the
        /// contents end up in, not its parent. Stops at the first failure.
        /// </summary>
        public static ProcessOutput PushDirectory(string localDir, string remoteDir, bool suppressLogging = false)
        {
            ProcessOutput output = new ProcessOutput();
            if (!Directory.Exists(localDir))
            {
                return new ProcessOutput("", $"{localDir} not found, nothing pushed.\n");
            }

            string root = Path.GetFullPath(localDir).TrimEnd('\\', '/');
            remoteDir = remoteDir.TrimEnd('/');

            Func<string, string> toRemote = local =>
                remoteDir + "/" + local.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');

            List<string> remoteDirs = new List<string> { remoteDir };
            remoteDirs.AddRange(Directory.GetDirectories(root, "*", SearchOption.AllDirectories).Select(toRemote));
            foreach (string dir in remoteDirs)
            {
                if (!MakeRemoteDir(dir, suppressLogging, ref output))
                {
                    return output;
                }
            }

            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string remoteFile = toRemote(file);
                output += RunAdbProcess(ProcessArgs.Join(new[] { "push", file, remoteFile }), null, suppressLogging, out int exitCode);
                if (exitCode != 0)
                {
                    output += new ProcessOutput("", $"Could not push {Path.GetFileName(file)} to {remoteFile}; stopped copying {Path.GetFileName(root)}.\n");
                    return output;
                }
            }
            return output;
        }

        private static ProcessOutput RunAdbProcess(string command, string workingDir, bool suppressLogging, out int exitCode, int timeoutMs = DefaultTimeout)
        {
            exitCode = -1;
            if (!File.Exists(adbFilePath))
            {
                return new ProcessOutput("", "adb.exe not found");
            }

            settings.ADBFolder = adbFolderPath;
            settings.ADBPath = adbFilePath;
            settings.Save();

            string subcommand = GetAdbSubcommand(command);
            bool isConnectCommand = subcommand == "connect" || subcommand == "disconnect";
            int effectiveTimeoutMs = timeoutMs == DefaultTimeout ? GetDefaultTimeoutMs(command) : timeoutMs;

            if (DeviceID.Length > 1)
            {
                command = $"-s {ProcessArgs.Quote(DeviceID)} {command}";
            }

            string logcmd = command.Replace(Environment.CurrentDirectory, "CurrentDirectory");
            if (!suppressLogging && !command.Contains("dumpsys") && !command.Contains("shell pm list packages") && !command.Contains("KEYCODE_WAKEUP"))
            {
                _ = Logger.Log($"Running command: {logcmd}");
            }

            using (Process adb = new Process())
            {
                adb.StartInfo.FileName = adbFilePath;
                adb.StartInfo.Arguments = command;
                adb.StartInfo.RedirectStandardError = true;
                adb.StartInfo.RedirectStandardOutput = true;
                adb.StartInfo.CreateNoWindow = true;
                adb.StartInfo.UseShellExecute = false;
                adb.StartInfo.WorkingDirectory = string.IsNullOrEmpty(workingDir) ? adbFolderPath : workingDir;
                _ = adb.Start();

                string output = "";
                string error = "";

                try
                {
                    // Read both streams at once: reading stdout to the end before stderr
                    // deadlocks once adb fills the stderr pipe
                    var outputTask = adb.StandardOutput.ReadToEndAsync();
                    var errorTask = adb.StandardError.ReadToEndAsync();

                    bool exited;
                    if (effectiveTimeoutMs < 0)
                    {
                        adb.WaitForExit();
                        exited = true;
                    }
                    else
                    {
                        exited = adb.WaitForExit(effectiveTimeoutMs);
                    }

                    if (!exited)
                    {
                        // A wedged command (e.g. df on a hung mount) must not block its caller forever
                        try { adb.Kill(); } catch { }
                        adb.WaitForExit(1000);
                        if (isConnectCommand)
                        {
                            output = "Connection timed out";
                            error = "cannot connect: Connection timed out";
                        }
                        else
                        {
                            error = $"adb command timed out after {effectiveTimeoutMs / 1000} s";
                        }
                        Logger.Log($"ADB command timed out after {effectiveTimeoutMs} ms: {logcmd}", LogLevel.WARNING);
                    }
                    else
                    {
                        output = outputTask.Result;
                        error = errorTask.Result;
                        exitCode = adb.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"Error reading ADB output: {ex.Message}", LogLevel.WARNING);
                }

                if (error.Contains("ADB_VENDOR_KEYS") && !settings.AdbDebugWarned)
                {
                    ADBDebugWarning();
                }
                if (error.Contains("not enough storage space"))
                {
                    _ = FlexibleMessageBox.Show(Program.form, "There is not enough room on your device to install this package. Please clear AT LEAST 2x the amount of the app you are trying to install.");
                }
                if (!suppressLogging && !output.Contains("version") && !output.Contains("KEYCODE_WAKEUP") && !output.Contains("Filesystem") && !output.Contains("package:") && !output.Equals(null))
                {
                    _ = Logger.Log(output);
                }

                _ = Logger.Log(error, LogLevel.ERROR);
                return new ProcessOutput(output, error);
            }
        }

        // Executes a shell command on the device.
        private static void ExecuteShellCommand(AdbClient client, DeviceData device, string command)
        {
            var receiver = new ConsoleOutputReceiver();
            client.ExecuteRemoteCommand(command, device, receiver);
        }

        // Install errors that mean the install really failed. These keep their own handling (e.g. the reinstall prompt).
        internal static bool IsKnownInstallFailure(string message)
        {
            message = message ?? string.Empty;
            string[] markers =
            {
                "INSTALL_FAILED_", "INSTALL_PARSE_FAILED_", "signatures do not match",
                "INSUFFICIENT_STORAGE", "failed to install"
            };
            return markers.Any(m => message.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>
        /// Reads whether packageName is installed and at which version code, with an exact name match.
        /// Returns false if the device couldn't be read or its pm doesn't report version codes.
        /// </summary>
        internal static bool TryReadInstalledVersion(string packageName, out bool installed, out ulong versionCode)
        {
            installed = false;
            versionCode = 0;
            if (!SafePaths.IsValidPackageName(packageName))
            {
                return false;
            }

            ProcessOutput result = RunAdbProcess(
                ProcessArgs.Join(new[] { "shell", "pm list packages --show-versioncode " + packageName }),
                null, true, out int exitCode);
            if (exitCode != 0)
            {
                return false;
            }

            // pm filters by substring, so com.foo also lists com.foobar; look the name up exactly
            string[] packages = MainForm.ParsePmPackageList(result.Output, out Dictionary<string, ulong> versions);
            if (!packages.Contains(packageName, StringComparer.Ordinal))
            {
                return true; // not installed
            }
            if (versions == null || !versions.TryGetValue(packageName, out versionCode))
            {
                return false; // installed, version unknown
            }
            installed = true;
            return true;
        }

        /// <summary>
        /// Decides whether an install that threw actually worked: the device must now have the APK's
        /// version code, and that must be new (the package was absent, or at another version, before).
        /// Anything that couldn't be read counts as not installed.
        /// </summary>
        internal static bool IsInstallConfirmed(ulong? apkVersion,
            bool beforeRead, bool beforeInstalled, ulong beforeVersion,
            bool afterRead, bool afterInstalled, ulong afterVersion)
        {
            if (!apkVersion.HasValue || !beforeRead || !afterRead)
            {
                return false;
            }
            if (!afterInstalled || afterVersion != apkVersion.Value)
            {
                return false;
            }
            // Already at this version before the install: the device can't tell us whether it worked
            return !(beforeInstalled && beforeVersion == apkVersion.Value);
        }

        private static bool CheckInstallOnDevice(string apkPath, string packageName,
            bool beforeRead, bool beforeInstalled, ulong beforeVersion)
        {
            try
            {
                string badging = GeneralUtilities.GetApkBadging(apkPath);
                string apkPackage = GeneralUtilities.ParseApkPackageName(badging);
                ulong? apkVersion = GeneralUtilities.ParseApkVersionCode(badging);
                if (!string.Equals(apkPackage, packageName, StringComparison.Ordinal))
                {
                    _ = Logger.Log($"Install check skipped: the APK's package '{apkPackage}' isn't '{packageName}'.", LogLevel.WARNING);
                    return false;
                }

                bool afterRead = TryReadInstalledVersion(packageName, out bool afterInstalled, out ulong afterVersion);
                bool confirmed = IsInstallConfirmed(apkVersion, beforeRead, beforeInstalled, beforeVersion,
                    afterRead, afterInstalled, afterVersion);

                string Describe(bool read, bool installed, ulong version) =>
                    !read ? "unreadable" : installed ? $"v{version}" : "not installed";
                _ = Logger.Log($"Install check for {packageName}: APK v{(apkVersion.HasValue ? apkVersion.Value.ToString() : "?")}, " +
                               $"before {Describe(beforeRead, beforeInstalled, beforeVersion)}, " +
                               $"after {Describe(afterRead, afterInstalled, afterVersion)} -> {(confirmed ? "installed" : "not confirmed")}");
                return confirmed;
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Install check failed: {ex.Message}", LogLevel.WARNING);
                return false;
            }
        }

        // Routes automatic renaming through the existing PackageManager installation path.
        public static Task<ProcessOutput> SideloadWithProgressAsync(
            string path,
            Action<float, TimeSpan?> progressCallback = null,
            Action<string> statusCallback = null,
            string packagename = "",
            string gameName = "",
            CancellationToken cancellationToken = default(CancellationToken),
            bool skipAutomaticRename = false,
            string[] installArguments = null,
            bool? automaticPackageRenamingAtStart = null)
        {
            bool featureEnabled = (automaticPackageRenamingAtStart ?? QuestRenamerSettings.Current.Enabled) && !skipAutomaticRename;
            bool automaticRenameEnabled = automaticPackageRenamingAtStart ?? QuestRenamerSettings.Current.AutoRenameBeforeInstall;
            return QuestApkRenamerRules.RouteInstallationAsync(
                featureEnabled,
                automaticRenameEnabled,
                token => InstallAutomaticallyAsync(path, progressCallback, statusCallback, gameName, token, installArguments),
                token => SideloadCoreAsync(path, progressCallback, statusCallback, packagename, gameName, token, installArguments),
                cancellationToken);
        }

        internal static bool AutomaticPackageRenamingEnabled =>
            QuestRenamerSettings.Current.Enabled && QuestRenamerSettings.Current.AutoRenameBeforeInstall;

        private static async Task<ProcessOutput> InstallAutomaticallyAsync(
            string path,
            Action<float, TimeSpan?> progressCallback,
            Action<string> statusCallback,
            string gameName,
            CancellationToken token,
            string[] installArguments)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (Interlocked.CompareExchange(ref _automaticRenameCancellation, linked, null) != null)
                    return new ProcessOutput("", "Another automatic APK rename is already in progress. The original APK was not installed.");
                try
                {
                    return await QuestApkRenamer.InstallAutomaticallyAsync(path, progressCallback, statusCallback, gameName, linked.Token, installArguments).ConfigureAwait(false);
                }
                catch (QuestApkInstallCompletedCancellationException ex)
                {
                    statusCallback?.Invoke(ex.Message);
                    return new ProcessOutput(gameName + ": APK installed and verified; cancellation was requested during the active ADB install, so post-install game-data transfer was cancelled.\n", "");
                }
                catch (OperationCanceledException)
                {
                    return new ProcessOutput("", "Automatic APK renaming was cancelled. The original APK was not installed.");
                }
                catch (Exception ex)
                {
                    Logger.Log("Automatic APK rename/install failed: " + ex, LogLevel.ERROR);
                    statusCallback?.Invoke("Automatic APK processing failed");
                    return new ProcessOutput("", "Automatic APK processing failed; the original APK was not installed. " + ex.Message);
                }
                finally
                {
                    Interlocked.CompareExchange(ref _automaticRenameCancellation, null, linked);
                }
            }
        }

        public static void CancelAutomaticPackageRename()
        {
            try { Interlocked.CompareExchange(ref _automaticRenameCancellation, null, null)?.Cancel(); } catch { }
        }

        // Copies and installs an APK with real-time progress reporting using AdvancedSharpAdbClient
        private static async Task<ProcessOutput> SideloadCoreAsync(
            string path,
            Action<float, TimeSpan?> progressCallback = null,
            Action<string> statusCallback = null,
            string packagename = "",
            string gameName = "",
            CancellationToken cancellationToken = default(CancellationToken),
            string[] installArguments = null)
        {
            statusCallback?.Invoke("Installing APK...");
            progressCallback?.Invoke(0, null);

            // The package's state before the install, so an unclear install error can be checked against the device
            bool canCheckDevice = SafePaths.IsValidPackageName(packagename);
            bool beforeRead = false, beforeInstalled = false;
            ulong beforeVersion = 0;

            try
            {
                var device = GetCurrentDevice();
                if (device.Serial == null)
                {
                    return new ProcessOutput("", "No device connected");
                }

                var client = GetAdbClient();
                var packageManager = new PackageManager(client, device);

                statusCallback?.Invoke("Installing APK...");

                // Throttle UI updates to prevent lag
                DateTime lastProgressUpdate = DateTime.MinValue;
                float lastReportedPercent = -1;
                const int ThrottleMs = 100; // Update UI every 100ms

                // Shared ETA engine (percent-units)
                var eta = new EtaEstimator(alpha: 0.05, reanchorThreshold: 0.20);

                // Create install progress handler
                Action<InstallProgressEventArgs> installProgress = (args) =>
                {
                    float percent = 0;
                    string status = null;
                    TimeSpan? displayEta = null;

                    switch (args.State)
                    {
                        case PackageInstallProgressState.Preparing:
                            percent = 0;
                            status = "Preparing...";
                            eta.Reset();
                            break;

                        case PackageInstallProgressState.Uploading:
                            percent = (float)args.UploadProgress;

                            // Update ETA engine using percent as units (0..100)
                            if (percent > 0 && percent < 100)
                            {
                                eta.Update(totalUnits: 100, doneUnits: (long)Math.Round(percent));
                                displayEta = eta.GetDisplayEta();
                            }
                            else
                            {
                                displayEta = eta.GetDisplayEta();
                            }

                            status = $"Installing · {percent:0.0}%";
                            break;

                        case PackageInstallProgressState.Installing:
                            percent = 100;
                            status = "Completing Installation...";
                            displayEta = null;
                            break;

                        case PackageInstallProgressState.Finished:
                            percent = 100;
                            status = "";
                            displayEta = null;
                            break;

                        default:
                            percent = 100;
                            status = "";
                            displayEta = null;
                            break;
                    }

                    var updateNow = DateTime.UtcNow;
                    bool shouldUpdate = (updateNow - lastProgressUpdate).TotalMilliseconds >= ThrottleMs
                                        || Math.Abs(percent - lastReportedPercent) >= 0.1f
                                        || args.State != PackageInstallProgressState.Uploading;

                    if (shouldUpdate)
                    {
                        lastProgressUpdate = updateNow;
                        lastReportedPercent = percent;

                        // ETA goes back via progress callback (label); status remains percent-only string for inner bar
                        progressCallback?.Invoke(percent, displayEta);
                        if (status != null) statusCallback?.Invoke(status);
                    }
                };

                cancellationToken.ThrowIfCancellationRequested();
                if (canCheckDevice)
                {
                    await Task.Run(() =>
                    {
                        beforeRead = TryReadInstalledVersion(packagename, out bool installed, out ulong version);
                        beforeInstalled = installed;
                        beforeVersion = version;
                    });
                }
                cancellationToken.ThrowIfCancellationRequested();
                int cancellationRequestedDuringInstall = 0;
                using (cancellationToken.Register(() =>
                {
                    Interlocked.Exchange(ref cancellationRequestedDuringInstall, 1);
                    statusCallback?.Invoke("Cancellation requested; the active ADB installation cannot be interrupted safely. Waiting for the installer to finish...");
                }))
                {
                    await Task.Run(() => packageManager.InstallPackage(path, installProgress, installArguments ?? new string[0]));
                }

                progressCallback?.Invoke(100, null);
                statusCallback?.Invoke("");

                string cancellationNote = Volatile.Read(ref cancellationRequestedDuringInstall) != 0
                    ? " (cancellation was requested during installation; the active install completed safely)"
                    : "";
                return new ProcessOutput($"{gameName}: Success{cancellationNote}\n");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log($"SideloadWithProgressAsync error: {ex.Message}", LogLevel.ERROR);

                // AdvancedSharpAdbClient throws "An unknown error occurred." when it can't parse pm's answer,
                // even when the install worked. For such unclear errors, ask the device what's installed now.
                if (canCheckDevice && !IsKnownInstallFailure(ex.Message))
                {
                    bool installedOk = await Task.Run(() =>
                        CheckInstallOnDevice(path, packagename, beforeRead, beforeInstalled, beforeVersion));
                    if (installedOk)
                    {
                        Logger.Log($"{gameName}: install reported '{ex.Message}', but the device has the new version installed; treating it as a success.", LogLevel.WARNING);
                        progressCallback?.Invoke(100, null);
                        statusCallback?.Invoke("");
                        return new ProcessOutput($"{gameName}: Success (verified on device)\n");
                    }
                }

                // Signature mismatches and version downgrades can be fixed by reinstalling
                bool isReinstallEligible = ex.Message.Contains("signatures do not match") ||
                                           ex.Message.Contains("INSTALL_FAILED_VERSION_DOWNGRADE") ||
                                           ex.Message.Contains("failed to install");

                // For insufficient storage, offer reinstall if it's an upgrade
                // As uninstalling old version frees space for the new one
                bool isStorageIssue = ex.Message.Contains("INSUFFICIENT_STORAGE");
                bool isUpgrade = IsPackageInstalled(packagename);

                if (isStorageIssue && isUpgrade)
                {
                    isReinstallEligible = true;
                }

                if (isReinstallEligible && !CheckPackageName(packagename, "reinstall"))
                {
                    return new ProcessOutput("", $"{gameName}: Install failed and could not reinstall: invalid package name.\n");
                }

                if (isReinstallEligible)
                {
                    bool cancelClicked = false;

                    if (!settings.AutoReinstall)
                    {
                        string message = isStorageIssue
                            ? "Installation failed due to insufficient storage. Since this is an upgrade, Rookie can uninstall the old version first to free up space, then install the new version.\n\nRookie will also attempt to backup your save data and reinstall the game automatically, however some games do not store their saves in an accessible location (less than 5%). Continue with reinstall?"
                            : "In place upgrade has failed. Rookie will attempt to backup your save data and reinstall the game automatically, however some games do not store their saves in an accessible location (less than 5%). Continue with reinstall?";

                        string title = isStorageIssue ? "Insufficient Storage" : "In place upgrade failed";

                        Program.form.Invoke(() =>
                        {
                            DialogResult dialogResult1 = FlexibleMessageBox.Show(Program.form,
                                message, title, MessageBoxButtons.OKCancel);
                            if (dialogResult1 == DialogResult.Cancel)
                                cancelClicked = true;
                        });
                    }

                    if (cancelClicked)
                        return new ProcessOutput("", "Installation cancelled by user");

                    statusCallback?.Invoke("Performing reinstall...");

                    try
                    {
                        await Task.Run(() =>
                        {
                            var device = GetCurrentDevice();
                            var client = GetAdbClient();
                            var packageManager = new PackageManager(client, device);

                            statusCallback?.Invoke("Backing up save data...");
                            _ = RunAdbArgs(new[] { "pull", $"/sdcard/Android/data/{packagename}", Environment.CurrentDirectory });

                            statusCallback?.Invoke("Uninstalling old version...");
                            packageManager.UninstallPackage(packagename);

                            statusCallback?.Invoke("Reinstalling game...");
                            Action<InstallProgressEventArgs> reinstallProgress = (args) =>
                            {
                                if (args.State == PackageInstallProgressState.Uploading)
                                {
                                    progressCallback?.Invoke((float)args.UploadProgress, null);
                                }
                            };
                            packageManager.InstallPackage(path, reinstallProgress, installArguments ?? new string[0]);

                            statusCallback?.Invoke("Restoring save data...");
                            string directoryToDelete = SafePaths.CombineUnder(Environment.CurrentDirectory, packagename);
                            if (Directory.Exists(directoryToDelete))
                            {
                                _ = PushDirectory(directoryToDelete, $"/sdcard/Android/data/{packagename}");
                            }

                            if (Directory.Exists(directoryToDelete))
                            {
                                FileSystemUtilities.TryDeleteDirectory(directoryToDelete);
                            }
                        });

                        progressCallback?.Invoke(100, null);
                        return new ProcessOutput($"{gameName}: Reinstall: Success\n", "");
                    }
                    catch (Exception reinstallEx)
                    {
                        return new ProcessOutput("", $"{gameName}: Reinstall Failed: {reinstallEx.Message}\n");
                    }
                }

                // Return the error message so it's displayed to the user
                return new ProcessOutput("", $"\n{gameName}: {ex.Message}");
            }
        }

        // Copies OBB folder with real-time progress reporting using AdvancedSharpAdbClient
        public static async Task<ProcessOutput> CopyOBBWithProgressAsync(
            string localPath,
            Action<float, TimeSpan?> progressCallback = null,
            Action<string> statusCallback = null,
            string gameName = "")
        {
            string folderName = Path.GetFileName(localPath);

            if (!folderName.Contains("."))
            {
                return new ProcessOutput("No OBB Folder found");
            }

            if (!CheckPackageName(folderName, "copy OBB folder"))
            {
                return new ProcessOutput("", $"{gameName}: OBB transfer: skipped '{folderName}', not a valid package name\n");
            }

            try
            {
                var device = GetCurrentDevice();
                if (device.Serial == null)
                {
                    return new ProcessOutput("", "No device connected");
                }

                var client = GetAdbClient();
                string remotePath = $"/sdcard/Android/obb/{folderName}";

                statusCallback?.Invoke($"Preparing: {folderName}");
                progressCallback?.Invoke(0, null);

                // Delete existing OBB folder and create new one
                ExecuteShellCommand(client, device, "rm -rf " + ShellQuote(remotePath));
                ExecuteShellCommand(client, device, "mkdir -p " + ShellQuote(remotePath));

                // Get all files to push and calculate total size
                var files = Directory.GetFiles(localPath, "*", SearchOption.AllDirectories);
                long totalBytes = files.Sum(f => new FileInfo(f).Length);
                long transferredBytes = 0;

                // Throttle UI updates to prevent lag
                DateTime lastProgressUpdate = DateTime.MinValue;
                float lastReportedPercent = -1;
                const int ThrottleMs = 100; // Update UI every 100ms

                // Shared ETA engine (bytes-units)
                var eta = new EtaEstimator(alpha: 0.10, reanchorThreshold: 0.20);

                statusCallback?.Invoke($"Copying: {folderName}");
                DateTime pushStart = DateTime.UtcNow;

                using (var syncService = new SyncService(client, device))
                {
                    foreach (var file in files)
                    {
                        string relativePath = file.Substring(localPath.Length)
                                                  .TrimStart('\\', '/')
                                                  .Replace('\\', '/');
                        string remoteFilePath = $"{remotePath}/{relativePath}";
                        string fileName = Path.GetFileName(file);

                        // Ensure remote directory exists
                        string remoteDir = remoteFilePath.Substring(0, remoteFilePath.LastIndexOf('/'));
                        ExecuteShellCommand(client, device, "mkdir -p " + ShellQuote(remoteDir));

                        var fileInfo = new FileInfo(file);
                        long fileSize = fileInfo.Length;
                        long capturedTransferredBytes = transferredBytes;

                        Action<SyncProgressChangedEventArgs> progressHandler = (args) =>
                        {
                            long totalProgressBytes = capturedTransferredBytes + args.ReceivedBytesSize;

                            float overallPercent = totalBytes > 0
                                ? (float)(totalProgressBytes * 100.0 / totalBytes)
                                : 0f;

                            overallPercent = Math.Max(0, Math.Min(100, overallPercent));

                            // Update ETA engine in bytes
                            if (totalBytes > 0 && totalProgressBytes > 0 && overallPercent < 100)
                            {
                                eta.Update(totalUnits: totalBytes, doneUnits: totalProgressBytes);
                            }

                            TimeSpan? displayEta = eta.GetDisplayEta();

                            var now2 = DateTime.UtcNow;
                            bool shouldUpdate = (now2 - lastProgressUpdate).TotalMilliseconds >= ThrottleMs
                                                || Math.Abs(overallPercent - lastReportedPercent) >= 0.1f;

                            if (shouldUpdate)
                            {
                                lastProgressUpdate = now2;
                                lastReportedPercent = overallPercent;
                                progressCallback?.Invoke(overallPercent, displayEta);

                                // Average speed of the whole copy, shown once it has settled
                                double elapsed = (now2 - pushStart).TotalSeconds;
                                statusCallback?.Invoke(elapsed >= 0.5
                                    ? $"{fileName} · {totalProgressBytes / 1048576.0 / elapsed:F1} MB/s"
                                    : fileName);
                            }
                        };

                        using (var stream = File.OpenRead(file))
                        {
                            await Task.Run(() =>
                            {
                                syncService.Push(
                                    stream,
                                    remoteFilePath,
                                    UnixFileStatus.DefaultFileMode,
                                    DateTime.Now,
                                    progressHandler,
                                    false);
                            });
                        }

                        transferredBytes += fileSize;
                    }
                }

                progressCallback?.Invoke(100, null);
                statusCallback?.Invoke("");

                return new ProcessOutput($"{gameName}: OBB transfer: Success\n", "");
            }
            catch (Exception ex)
            {
                Logger.Log($"CopyOBBWithProgressAsync error: {ex.Message}", LogLevel.ERROR);
                return new ProcessOutput("", $"{gameName}: OBB transfer: Failed: {ex.Message}\n");
            }
        }

        public static void ADBDebugWarning()
        {
            Program.form.Invoke(() =>
            {
                DialogResult dialogResult = FlexibleMessageBox.Show(Program.form,
                    "If this is your first time, accept the prompt on your headset (\"Always Allow\").\r\n\r\nIf you don't see a prompt:\r\n  • Make sure developer mode is enabled\r\n  • Make sure your USB cable supports data\r\n  • Try a different USB port or cable\r\n  • Restart your headset\r\n  • If nothing else helped, click RESET ADB AUTH in the left panel under MISCELLANEOUS",
                    "ADB Debugging not enabled.", MessageBoxButtons.OKCancel);
                settings.AdbDebugWarned = true;
                settings.Save();
            });
        }

        public static string ResetAdbAuthorization()
        {
            try
            {
                // Kill the running ADB server
                RunAdbCommandToString("kill-server");
                _adbClient = null;
                _currentDevice = default;

                // Remove stale ADB vendor keys so a fresh RSA pair is generated on next start
                string androidDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android");
                string[] keyFiles = new[] { "adbkey", "adbkey.pub" };
                foreach (string keyFile in keyFiles)
                {
                    string path = Path.Combine(androidDir, keyFile);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        Logger.Log($"Deleted ADB key file: {path}");
                    }
                }

                // Restart the ADB server so new keys are generated
                settings.AdbDebugWarned = false;
                settings.Save();

                var server = new AdbServer();
                server.StartServer(adbFilePath, true);
                Logger.Log("ADB authorization reset complete. New keys generated.");

                return "ADB authorization reset successfully. Please re-authorize on your device when prompted.";
            }
            catch (Exception ex)
            {
                Logger.Log($"Error resetting ADB authorization: {ex.Message}", LogLevel.ERROR);
                return $"Error resetting ADB authorization: {ex.Message}";
            }
        }

        public static ProcessOutput UninstallPackage(string package)
        {
            if (!CheckPackageName(package, "uninstall"))
            {
                return new ProcessOutput("", $"{package}: not a valid package name, nothing uninstalled.");
            }

            ProcessOutput output = new ProcessOutput("", "");
            output += RunAdbArgs(new[] { "shell", "pm uninstall " + package }, timeoutMs: NoTimeout); // removing a large game's data can take a while

            // Prefix the output with the simple game name
            string label = Sideloader.gameNameToSimpleName(Sideloader.PackageNametoGameName(package));

            if (!string.IsNullOrEmpty(output.Output))
            {
                output.Output = $"{label}: {output.Output}";
            }

            if (!string.IsNullOrEmpty(output.Error))
            {
                output.Error = $"{label}: {output.Error}";
            }

            return output;
        }

        public static string GetAvailableSpace()
        {
            long totalSize = 0;
            long usedSize = 0;
            long freeSize = 0;

            string[] output = RunAdbCommandToString("shell df").Output.Split('\n');

            foreach (string currLine in output)
            {
                if (currLine.StartsWith("/dev/fuse") || currLine.StartsWith("/data/media"))
                {
                    string[] foo = currLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (foo.Length >= 4)
                    {
                        totalSize = long.Parse(foo[1]) / 1000;
                        usedSize = long.Parse(foo[2]) / 1000;
                        freeSize = long.Parse(foo[3]) / 1000;
                        break;
                    }
                }
            }

            return $"Total space: {string.Format("{0:0.00}", (double)totalSize / 1000)}GB\nUsed space: {string.Format("{0:0.00}", (double)usedSize / 1000)}GB\nFree space: {string.Format("{0:0.00}", (double)freeSize / 1000)}GB";
        }
    }

    internal class EtaEstimator
    {
        private readonly double _alpha;                  // EWMA smoothing
        private readonly double _reanchorThreshold;      // % difference required to re-anchor
        private readonly double _minSampleSeconds;       // ignore too-short dt

        private DateTime _lastSampleTimeUtc;
        private long _lastSampleDoneUnits;
        private double _smoothedUnitsPerSecond;

        private TimeSpan? _etaAnchorValue;
        private DateTime _etaAnchorTimeUtc;

        public EtaEstimator(double alpha, double reanchorThreshold, double minSampleSeconds = 0.15)
        {
            _alpha = alpha;
            _reanchorThreshold = reanchorThreshold;
            _minSampleSeconds = minSampleSeconds;
            Reset();
        }

        public void Reset()
        {
            _lastSampleTimeUtc = DateTime.UtcNow;
            _lastSampleDoneUnits = 0;
            _smoothedUnitsPerSecond = 0;
            _etaAnchorValue = null;
            _etaAnchorTimeUtc = DateTime.UtcNow;
        }

        // Updates internal rate estimate and re-anchors ETA
        // totalUnits: total work units (e.g., 100 for percent, or totalBytes for bytes)
        // doneUnits:  completed work units so far (e.g., percent, or bytes transferred)
        public void Update(long totalUnits, long doneUnits)
        {
            var now = DateTime.UtcNow;
            if (totalUnits <= 0) return;

            doneUnits = Math.Max(0, Math.Min(totalUnits, doneUnits));

            long remainingUnits = Math.Max(0, totalUnits - doneUnits);

            double dt = (now - _lastSampleTimeUtc).TotalSeconds;
            long dUnits = doneUnits - _lastSampleDoneUnits;

            if (dt >= _minSampleSeconds && dUnits > 0)
            {
                double instUnitsPerSecond = dUnits / dt;

                if (_smoothedUnitsPerSecond <= 0)
                    _smoothedUnitsPerSecond = instUnitsPerSecond;
                else
                    _smoothedUnitsPerSecond = _alpha * instUnitsPerSecond + (1 - _alpha) * _smoothedUnitsPerSecond;

                _lastSampleTimeUtc = now;
                _lastSampleDoneUnits = doneUnits;
            }

            if (_smoothedUnitsPerSecond > 1e-6 && remainingUnits > 0)
            {
                var newEta = TimeSpan.FromSeconds(remainingUnits / _smoothedUnitsPerSecond);
                if (newEta < TimeSpan.Zero) newEta = TimeSpan.Zero;

                if (!_etaAnchorValue.HasValue)
                {
                    _etaAnchorValue = newEta;
                    _etaAnchorTimeUtc = now;
                }
                else
                {
                    // What countdown would currently show
                    var predictedNow = _etaAnchorValue.Value - (now - _etaAnchorTimeUtc);
                    if (predictedNow < TimeSpan.Zero) predictedNow = TimeSpan.Zero;

                    double baseSeconds = Math.Max(1, predictedNow.TotalSeconds);
                    double diffRatio = Math.Abs(newEta.TotalSeconds - predictedNow.TotalSeconds) / baseSeconds;

                    if (diffRatio > _reanchorThreshold)
                    {
                        _etaAnchorValue = newEta;
                        _etaAnchorTimeUtc = now;
                    }
                }
            }
        }

        // Returns a countdown ETA for UI display
        public TimeSpan? GetDisplayEta()
        {
            if (!_etaAnchorValue.HasValue) return null;

            var remaining = _etaAnchorValue.Value - (DateTime.UtcNow - _etaAnchorTimeUtc);
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;

            return TimeSpan.FromSeconds(Math.Ceiling(remaining.TotalSeconds));
        }
    }
}
