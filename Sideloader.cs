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
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal class Sideloader
    {
        private static readonly SettingsManager settings = SettingsManager.Instance;
        public static string TempFolder = Path.Combine(Environment.CurrentDirectory, "temp");
        public static string CrashLogPath = "crashlog.txt";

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

        //List of all installed package names from connected device
        //public static List<string> InstalledPackageNames = new List<string>();        //Remove folder from device
        public static ProcessOutput RemoveFolder(string path)
        {
            if (path == "/sdcard/Android/obb/" || path == "sdcard/Android/data/")
            {
                return null;
            }
            return ADB.RunAdbCommandToString($"shell rm -r \"{path}\"");
        }

        public static ProcessOutput RemoveFile(string path)
        {
            return ADB.RunAdbCommandToString($"shell rm -f \"{path}\"");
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

            ProcessOutput output = new ProcessOutput();
            foreach (string zip in Directory.GetFiles(currfolder, "*.7z", SearchOption.TopDirectoryOnly))
            {
                Utilities.Zip.ExtractFile(zip, currfolder);
            }
            foreach (List<string> args in commands)
            {
                string display = "adb " + ProcessArgs.Join(args);
                Program.form.changeTitle($"Running {display}");
                _ = Logger.Log($"Running command: {display} from file: {path}");
                output += string.Equals(args[0], "push", StringComparison.OrdinalIgnoreCase)
                    ? RunInstallPush(args, currfolder)
                    : ADB.RunAdbArgs(args, currfolder);
                if (output.Error.Contains("mkdir"))
                {
                    output.Error = "";
                }

                if (output.Output.Contains("reserved"))
                {
                    output.Output = "";
                }
            }
            output.Output += "Custom install successful!";
            return output;
        }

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
            ProcessOutput output = ADB.UninstallPackage(packagename);
            Program.form.changeTitle("");
            _ = Sideloader.RemoveFolder("/sdcard/Android/obb/" + packagename);
            _ = Sideloader.RemoveFolder("/sdcard/Android/data/" + packagename);
            return output;
        }

        public static void BackupGame(string packagename)
        {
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
            _ = ADB.RunAdbCommandToString($"pull \"/sdcard/Android/data/{packagename}\" \"{CurrBackups}\"");
        }

        public static ProcessOutput DeleteFile(string GameName)
        {
            ProcessOutput output = new ProcessOutput("", "");

            string packageName = Sideloader.gameNameToPackageName(GameName);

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

            ProcessOutput output = ADB.RunAdbCommandToString("shell pm path " + packageName);

            string apkPath = output.Output; //Get apk

            apkPath = apkPath.Remove(apkPath.Length - 1);
            apkPath = apkPath.Remove(0, 8); //remove package:
            apkPath = apkPath.Remove(apkPath.Length - 1);
            if (File.Exists($"{settings.ADBFolder}\\base.apk"))
            {
                File.Delete($"{settings.ADBFolder}\\base.apk");
            }

            if (File.Exists($"{settings.MainDir}\\{packageName}\\{packageName}.apk"))
            {
                File.Delete($"{settings.MainDir}\\{packageName}\\{packageName}.apk");
            }

            output += ADB.RunAdbCommandToString("pull " + apkPath); //pull apk

            if (Directory.Exists($"{settings.MainDir}\\{packageName}"))
            {
                FileSystemUtilities.TryDeleteDirectory($"{settings.MainDir}\\{packageName}");
            }

            _ = Directory.CreateDirectory($"{settings.MainDir}\\{packageName}");

            File.Move($"{settings.ADBFolder}\\base.apk", $"{settings.MainDir}\\{packageName}\\{packageName}.apk");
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
