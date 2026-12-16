using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal class Sideloader
    {
        private static readonly SettingsManager settings = SettingsManager.Instance;
        private static readonly object ActiveInstallScriptsLock = new object();
        private static readonly HashSet<CancellationTokenSource> ActiveInstallScripts = new HashSet<CancellationTokenSource>();
        public static string TempFolder = Path.Combine(Environment.CurrentDirectory, "temp");
        public static string CrashLogPath = "crashlog.txt";

        public static void CancelActiveInstallScripts()
        {
            CancellationTokenSource[] active;
            lock (ActiveInstallScriptsLock) active = ActiveInstallScripts.ToArray();
            foreach (CancellationTokenSource cancellation in active)
            {
                try { cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        //push user.json to device (required for some devices like oculus quest)
        public static void PushUserJsons()
        {
            foreach (string userJson in UsernameForm.userJsons)
            {
                UsernameForm.createUserJsonByName(Utilities.GeneralUtilities.randomString(16), userJson);
                _ = ADB.PushFile(Path.Combine(Environment.CurrentDirectory, userJson), "/sdcard/" + userJson);
                File.Delete(userJson);
            }
        }

        // Folders on the device that must never be deleted as a whole
        private static readonly HashSet<string> ProtectedRemoteFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/sdcard/Android/obb", "/sdcard/Android/data", "/sdcard/Android/media"
        };

        /// <summary>
        /// True if a recursive delete of the device folder <paramref name="path"/> must be refused:
        /// a relative path, one containing "..", /sdcard/Android/obb, /sdcard/Android/data,
        /// /sdcard/Android/media, or anything with fewer than three levels (/, /sdcard, /sdcard/Android, ...).
        /// /storage/emulated/0 and /storage/self/primary count as /sdcard.
        /// </summary>
        internal static bool IsProtectedRemoteFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return true;
            }

            string normalized = path.Trim().Replace('\\', '/');
            if (!normalized.StartsWith("/"))
            {
                return true;
            }

            List<string> segments = normalized.Split('/').Where(s => s.Length > 0 && s != ".").ToList();
            if (segments.Contains(".."))
            {
                return true;
            }

            string joined = "/" + string.Join("/", segments);
            foreach (string alias in new[] { "/storage/emulated/0", "/storage/self/primary" })
            {
                if (joined.Equals(alias, StringComparison.OrdinalIgnoreCase) ||
                    joined.StartsWith(alias + "/", StringComparison.OrdinalIgnoreCase))
                {
                    joined = "/sdcard" + joined.Substring(alias.Length);
                    break;
                }
            }

            int depth = joined.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Length;
            return depth < 3 || ProtectedRemoteFolders.Contains(joined);
        }

        // Removes a folder on the device, unless it is one of the protected folders above
        public static ProcessOutput RemoveFolder(string path)
        {
            if (IsProtectedRemoteFolder(path))
            {
                _ = Logger.Log($"Refused to delete device folder '{path}'", LogLevel.WARNING);
                return new ProcessOutput("", $"Refused to delete {path} on the device.\n");
            }
            // Deleting a large OBB or data folder can take a while
            return ADB.RunAdbArgs(new[] { "shell", "rm -r " + ADB.ShellQuote(path) }, timeoutMs: ADB.NoTimeout);
        }

        public static ProcessOutput RemoveFile(string path)
        {
            return ADB.RunAdbArgs(new[] { "shell", "rm -f " + ADB.ShellQuote(path) });
        }

        // adb subcommands an install.txt may use
        private static readonly HashSet<string> InstallTxtSubcommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "install", "install-multiple", "push", "pull", "shell", "uninstall"
        };

        //For games that require manual install, like having another folder that isnt an obb
        public static ProcessOutput RunADBCommandsFromFile(string path)
        {
            string currfolder = Path.GetDirectoryName(Path.GetFullPath(path));

            if (!TryParseInstallFile(path, currfolder, out List<List<string>> commands, out string parseError))
            {
                _ = Logger.Log($"Refusing to run {path}: {parseError}", LogLevel.ERROR);
                return new ProcessOutput("", $"{Path.GetFileName(path)} was not run: {parseError}\n");
            }

            if (!ConfirmInstallCommands(path, commands))
            {
                _ = Logger.Log($"User declined to run {path}");
                return new ProcessOutput("", $"{Path.GetFileName(path)} was not run (cancelled).\n");
            }

            var scriptCancellation = new CancellationTokenSource();
            bool automaticRenamingAtStart = ADB.AutomaticPackageRenamingEnabled;
            lock (ActiveInstallScriptsLock) ActiveInstallScripts.Add(scriptCancellation);
            try
            {
                return RunParsedInstallCommands(path, currfolder, commands, scriptCancellation.Token, automaticRenamingAtStart);
            }
            finally
            {
                lock (ActiveInstallScriptsLock) ActiveInstallScripts.Remove(scriptCancellation);
                scriptCancellation.Dispose();
            }
        }

        private static ProcessOutput RunParsedInstallCommands(string path, string folder, List<List<string>> commands, CancellationToken token, bool automaticRenamingAtStart)
        {
            ProcessOutput output = new ProcessOutput();
            foreach (string zip in Directory.GetFiles(folder, "*.7z", SearchOption.TopDirectoryOnly))
            {
                if (token.IsCancellationRequested) return new ProcessOutput(output.Output, "Install script was canceled before its ADB commands began.\n");
                Utilities.Zip.ExtractFile(zip, folder);
            }
            foreach (List<string> args in commands)
            {
                if (token.IsCancellationRequested)
                {
                    output.Error += "Install script canceled between commands; no later command was run.\n";
                    return output;
                }
                string display = "adb " + ProcessArgs.Join(args);
                Program.form.changeTitle($"Running {display}");
                _ = Logger.Log($"Running command: {display} from file: {path}");
                bool installCommand = string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(args[0], "install-multiple", StringComparison.OrdinalIgnoreCase);
                if (automaticRenamingAtStart && installCommand)
                {
                    output += RunAutomaticPackageInstallCommand(args, folder, token, automaticRenamingAtStart);
                    if (!string.IsNullOrWhiteSpace(output.Error)) return output;
                }
                else if (automaticRenamingAtStart && IsIndirectPackageInstallCommand(args))
                {
                    output += new ProcessOutput("", "Automatic package renaming cannot safely rewrite APKs installed through an install.txt shell package-manager command. No APK was installed by this command; use a supported single-APK adb install command.\n");
                    return output;
                }
                else
                {
                    output += string.Equals(args[0], "push", StringComparison.OrdinalIgnoreCase)
                        ? RunInstallPush(args, folder)
                        : ADB.RunAdbArgs(args, folder, timeoutMs: ADB.NoTimeout); // install.txt shell steps may be long
                }
                if (output.Error.Contains("mkdir")) output.Error = "";
                if (output.Output.Contains("reserved")) output.Output = "";
                if (token.IsCancellationRequested)
                {
                    output.Error += "Install script cancellation was requested while the current command was active; that command has completed and no later command was run.\n";
                    return output;
                }
            }
            output.Output += "Custom install successful!";
            return output;
        }

        internal static ProcessOutput RunAutomaticPackageInstallCommand(IList<string> args, string folder, CancellationToken cancellationToken = default(CancellationToken), bool? automaticPackageRenamingAtStart = null)
        {
            if (args == null || args.Count == 0) return new ProcessOutput("", "Automatic package renaming received an empty install command. No APK was installed.\n");
            if (string.Equals(args[0], "install-multiple", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "install-multi-package", StringComparison.OrdinalIgnoreCase))
                return new ProcessOutput("", "Automatic package renaming cannot safely process split-APK or multi-package install commands. No APK from this command was installed. Use a supported single-APK install command or disable automatic package renaming for this operation.\n");

            var installOptions = new List<string>();
            var apkPaths = new List<string>();
            bool afterSeparator = false;
            for (int i = 1; i < args.Count; i++)
            {
                string argument = args[i];
                if (afterSeparator) { apkPaths.Add(argument); continue; }
                if (argument == "--") { afterSeparator = true; continue; }
                if (!argument.StartsWith("-", StringComparison.Ordinal)) { apkPaths.Add(argument); continue; }

                if (InstallArgumentsWithValue.Contains(argument))
                {
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                        return new ProcessOutput("", "Automatic package renaming could not parse the install command's " + argument + " value. No APK was installed.\n");
                    installOptions.Add(argument);
                    installOptions.Add(args[++i]);
                }
                else if (InstallArgumentsWithoutValue.Contains(argument)) installOptions.Add(argument);
                else return new ProcessOutput("", "Automatic package renaming does not support install option " + argument + ". No APK was installed; the command was not passed through to adb.\n");
            }

            if (apkPaths.Count != 1 || !string.Equals(Path.GetExtension(apkPaths[0]), ".apk", StringComparison.OrdinalIgnoreCase))
                return new ProcessOutput("", "Automatic package renaming supports exactly one local .apk file per install command. No APK was installed.\n");

            string apkPath;
            try { apkPath = Path.GetFullPath(Path.IsPathRooted(apkPaths[0]) ? apkPaths[0] : SafePaths.CombineUnder(folder, apkPaths[0])); }
            catch (Exception ex) { return new ProcessOutput("", "Automatic package renaming refused the install path: " + ex.Message + "\n"); }
            if (!File.Exists(apkPath)) return new ProcessOutput("", "Automatic package renaming could not find the install APK: " + apkPaths[0] + ". No APK was installed.\n");

            try
            {
                return ADB.SideloadWithProgressAsync(apkPath,
                    statusCallback: message => { if (!string.IsNullOrWhiteSpace(message)) Logger.Log("Install script: " + message); },
                    gameName: Path.GetFileNameWithoutExtension(apkPath),
                    cancellationToken: cancellationToken,
                    installArguments: installOptions.ToArray(),
                    automaticPackageRenamingAtStart: automaticPackageRenamingAtStart).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return new ProcessOutput("", "Automatic APK processing was canceled before installation completed; the original APK was not installed.\n");
            }
            catch (Exception ex)
            {
                return new ProcessOutput("", "Automatic APK processing failed; no unprocessed APK was installed. " + ex.Message + "\n");
            }
        }

        internal static bool IsIndirectPackageInstallCommand(IList<string> args)
        {
            return args != null && args.Count > 1 && string.Equals(args[0], "shell", StringComparison.OrdinalIgnoreCase) &&
                System.Text.RegularExpressions.Regex.IsMatch(string.Join(" ", args.Skip(1)), @"(?:\bpm\s+install(?:-multiple)?\b|\bcmd\s+package\s+install\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private static readonly HashSet<string> InstallArgumentsWithoutValue = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "-r", "-t", "-d", "-g", "-l", "--instant", "--full", "--dont-kill", "--fastdeploy", "--no-fastdeploy",
            "--no-streaming", "--streaming", "--no-incremental", "--incremental", "--force-queryable", "--staged",
            "--bypass-low-target-sdk-block", "--restrict-permissions"
        };

        private static readonly HashSet<string> InstallArgumentsWithValue = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "-S", "--abi", "--user", "--install-location", "--staged-ready-timeout"
        };

        // Runs an install.txt "push LOCAL... REMOTE" through the push helpers, so the target folder is
        // created first and folders are copied file by file. Options such as --sync are ignored.
        private static ProcessOutput RunInstallPush(List<string> args, string folder)
        {
            List<string> positional = args.Skip(1).Where(a => !a.StartsWith("-")).ToList();
            if (positional.Count < 2)
            {
                return new ProcessOutput("", "push needs a local path and a device path.\n");
            }

            string remote = positional[positional.Count - 1];
            List<string> locals = positional.Take(positional.Count - 1).ToList();
            // Several sources, or a trailing slash, mean REMOTE is the folder they go into
            bool remoteIsFolder = remote.EndsWith("/") || locals.Count > 1;

            ProcessOutput output = new ProcessOutput();
            foreach (string local in locals)
            {
                // Already checked to be inside the install folder by TryParseInstallFile
                string localPath = SafePaths.CombineUnder(folder, local);
                string name = Path.GetFileName(localPath.TrimEnd('\\', '/'));

                if (File.Exists(localPath))
                {
                    output += ADB.PushFile(localPath, remoteIsFolder ? remote.TrimEnd('/') + "/" + name : remote);
                }
                else if (Directory.Exists(localPath))
                {
                    // Like adb: into REMOTE/<name> when REMOTE is (or already exists as) a folder, else as REMOTE
                    bool into = remoteIsFolder || ADB.RemoteDirectoryExists(remote);
                    output += ADB.PushDirectory(localPath, into ? remote.TrimEnd('/') + "/" + name : remote);
                }
                else
                {
                    output += new ProcessOutput("", $"{local} not found, nothing pushed.\n");
                }
            }
            return output;
        }

        // Parses every adb line of an install.txt. Lines that don't start with "adb" are ignored, as before.
        // Fails if any adb line is invalid, uses a subcommand outside the allowlist, or names a local
        // file outside the install.txt folder.
        private static bool TryParseInstallFile(string path, string folder, out List<List<string>> commands, out string error)
        {
            commands = new List<List<string>>();
            error = null;

            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception ex)
            {
                error = $"could not read the file ({ex.Message})";
                return false;
            }

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (!line.StartsWith("adb", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!ADB.ParseAdbCommandLine(line, out List<string> args, out string lineError))
                {
                    error = $"line {i + 1}: {lineError}\n{line}";
                    return false;
                }

                if (!InstallTxtSubcommands.Contains(args[0]))
                {
                    error = $"line {i + 1}: \"adb {args[0]}\" isn't allowed in an install file.\n{line}";
                    return false;
                }

                foreach (string local in GetLocalPathArgs(args))
                {
                    try
                    {
                        _ = SafePaths.CombineUnder(folder, local);
                    }
                    catch (UnsafePathException)
                    {
                        error = $"line {i + 1}: \"{local}\" is outside the install folder.\n{line}";
                        return false;
                    }
                }

                commands.Add(args);
            }

            if (commands.Count == 0)
            {
                error = "it contains no adb commands.";
                return false;
            }
            return true;
        }

        // The arguments of an adb command that name files on this PC.
        private static IEnumerable<string> GetLocalPathArgs(List<string> args)
        {
            List<string> positional = args.Skip(1).Where(a => !a.StartsWith("-")).ToList();
            switch (args[0].ToLowerInvariant())
            {
                case "install":
                case "install-multiple":
                    return positional;
                case "push": // push LOCAL... REMOTE
                    return positional.Take(Math.Max(0, positional.Count - 1));
                case "pull": // pull REMOTE... [LOCAL]
                    return positional.Count >= 2 ? positional.Skip(positional.Count - 1) : Enumerable.Empty<string>();
                default:
                    return Enumerable.Empty<string>();
            }
        }

        // Lists the parsed commands and asks the user before running anything.
        private static bool ConfirmInstallCommands(string path, List<List<string>> commands)
        {
            string list = string.Join("\n", commands.Select(a => "adb " + ProcessArgs.Join(a)));
            string text = $"{Path.GetFileName(path)} in \"{Path.GetDirectoryName(path)}\" wants to run these commands on your device:\n\n" +
                          $"{list}\n\n" +
                          "Only continue if you trust where this file came from. Run them?";

            Func<DialogResult> ask = () => FlexibleMessageBox.Show(Program.form, text, "Run install instructions?",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            DialogResult result = Program.form != null && Program.form.InvokeRequired
                ? (DialogResult)Program.form.Invoke(ask)
                : ask();
            return result == DialogResult.Yes;
        }

        //Recursive sideload any apk file
        public static ProcessOutput RecursiveOutput = new ProcessOutput();
        public static async Task RecursiveSideloadAsync(
            string FolderPath,
            Action<float, TimeSpan?> progressCallback = null,
            Action<string> statusCallback = null)
        {
            try
            {
                foreach (string f in Directory.GetFiles(FolderPath))
                {
                    if (Path.GetExtension(f) == ".apk")
                    {
                        string gameName = Path.GetFileNameWithoutExtension(f);
                        statusCallback?.Invoke(gameName);
                        RecursiveOutput += await ADB.SideloadWithProgressAsync(f, progressCallback, statusCallback, "", gameName);
                    }
                }

                foreach (string d in Directory.GetDirectories(FolderPath))
                {
                    await RecursiveSideloadAsync(d, progressCallback, statusCallback);
                }
            }
            catch (Exception ex) { _ = Logger.Log(ex.Message, LogLevel.ERROR); }
        }

        //Recursive copy any obb folder
        public static async Task RecursiveCopyOBBAsync(
            string FolderPath,
            Action<float, TimeSpan?> progressCallback = null,
            Action<string> statusCallback = null)
        {
            try
            {
                foreach (string d in Directory.GetDirectories(FolderPath))
                {
                    string folderName = Path.GetFileName(d);
                    if (folderName.Contains("."))
                    {
                        statusCallback?.Invoke(folderName);
                        RecursiveOutput += await ADB.CopyOBBWithProgressAsync(d, progressCallback, statusCallback, folderName);
                    }
                    else
                    {
                        await RecursiveCopyOBBAsync(d, progressCallback, statusCallback);
                    }
                }
            }
            catch (Exception ex) { _ = Logger.Log(ex.Message, LogLevel.ERROR); }
        }

        // Removes the game package and its OBB + Data Folders.
        public static ProcessOutput UninstallGame(string packagename)
        {
            if (!ADB.CheckPackageName(packagename, "uninstall"))
            {
                return new ProcessOutput("", $"{packagename}: not a valid package name, nothing uninstalled.");
            }

            ProcessOutput output = ADB.UninstallPackage(packagename);
            Program.form.changeTitle("");
            _ = Sideloader.RemoveFolder("/sdcard/Android/obb/" + packagename);
            _ = Sideloader.RemoveFolder("/sdcard/Android/data/" + packagename);
            return output;
        }

        public static void BackupGame(string packagename)
        {
            if (!ADB.CheckPackageName(packagename, "back up save data"))
            {
                return;
            }

            MainForm.backupFolder = settings.GetEffectiveBackupDir();
            if (!Directory.Exists(MainForm.backupFolder))
            {
                _ = Directory.CreateDirectory(MainForm.backupFolder);
            }
            Program.form.changeTitle($"Attempting to backup any savedata to {MainForm.backupFolder}\\Rookie Backups...");
            _ = new ProcessOutput("", "");
            string date_str = DateTime.Today.ToString("yyyy.MM.dd");
            string CurrBackups = Path.Combine(MainForm.backupFolder, date_str);
            if (!Directory.Exists(CurrBackups))
            {
                _ = Directory.CreateDirectory(CurrBackups);
            }
            _ = ADB.RunAdbArgs(new[] { "pull", $"/sdcard/Android/data/{packagename}", CurrBackups });
        }

        public static ProcessOutput DeleteFile(string GameName)
        {
            ProcessOutput output = new ProcessOutput("", "");

            string packageName = Sideloader.gameNameToPackageName(GameName);
            if (!ADB.CheckPackageName(packageName, "delete QU settings"))
            {
                return output;
            }

            DialogResult dialogResult = FlexibleMessageBox.Show(Program.form, $"Are you sure you want to uninstall custom QU settings for {packageName}? this CANNOT be undone!", "WARNING!", MessageBoxButtons.YesNo);
            if (dialogResult != DialogResult.Yes)
            {
                return output;
            }

            output = Sideloader.RemoveFile($"/sdcard/Android/data/{packageName}/private/Config.Json");

            return output;
        }

        //Extracts apk from device, saves it by package name to sideloader folder
        public static ProcessOutput getApk(string GameName)
        {
            _ = new ProcessOutput("", "");

            string packageName = Sideloader.gameNameToPackageName(GameName);
            if (!ADB.CheckPackageName(packageName, "extract the APK"))
            {
                return new ProcessOutput("", $"{packageName}: not a valid package name, APK not extracted.\n");
            }

            ProcessOutput output = ADB.RunAdbArgs(new[] { "shell", "pm path " + packageName });

            string apkPath = output.Output; //Get apk

            apkPath = apkPath.Remove(apkPath.Length - 1);
            apkPath = apkPath.Remove(0, 8); //remove package:
            apkPath = apkPath.Remove(apkPath.Length - 1);
            if (File.Exists($"{settings.ADBFolder}\\base.apk"))
            {
                File.Delete($"{settings.ADBFolder}\\base.apk");
            }

            string packageDir = SafePaths.CombineUnder(settings.MainDir, packageName);
            string packageApk = Path.Combine(packageDir, packageName + ".apk");
            if (File.Exists(packageApk))
            {
                File.Delete(packageApk);
            }

            output += ADB.RunAdbArgs(new[] { "pull", apkPath }); //pull apk

            if (Directory.Exists(packageDir))
            {
                FileSystemUtilities.TryDeleteDirectory(packageDir);
            }

            _ = Directory.CreateDirectory(packageDir);

            File.Move($"{settings.ADBFolder}\\base.apk", packageApk);
            return output;
        }

        public static string gameNameToPackageName(string gameName)
        {
            foreach (string[] game in SideloaderRCLONE.games)
            {
                if (gameName.Equals(game[SideloaderRCLONE.GameNameIndex]) || gameName.Equals(game[SideloaderRCLONE.ReleaseNameIndex]))
                    return game[SideloaderRCLONE.PackageNameIndex];
            }
            return gameName;
        }

        public static string gameNameToVersionCode(string gameName)
        {
            foreach (string[] game in SideloaderRCLONE.games)
            {
                if (gameName.Equals(game[SideloaderRCLONE.GameNameIndex]) || gameName.Equals(game[SideloaderRCLONE.ReleaseNameIndex]))
                    return game[SideloaderRCLONE.VersionCodeIndex];
            }
            return gameName;
        }

        public static string PackageNametoGameName(string packageName)
        {
            foreach (string[] game in SideloaderRCLONE.games)
            {
                if (packageName.Equals(game[SideloaderRCLONE.PackageNameIndex]))
                    return game[SideloaderRCLONE.ReleaseNameIndex];
            }
            return packageName;
        }

        public static string gameNameToSimpleName(string gameName)
        {
            foreach (string[] game in SideloaderRCLONE.games)
            {
                if (gameName.Equals(game[SideloaderRCLONE.GameNameIndex]) || gameName.Equals(game[SideloaderRCLONE.ReleaseNameIndex]))
                    return game[SideloaderRCLONE.GameNameIndex];
            }
            return gameName;
        }

        public static string PackageNameToSimpleName(string packageName)
        {
            foreach (string[] game in SideloaderRCLONE.games)
            {
                if (packageName.Contains(game[SideloaderRCLONE.PackageNameIndex]))
                    return game[SideloaderRCLONE.GameNameIndex];
            }
            return packageName;
        }
    }
}
