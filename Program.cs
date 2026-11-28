using AndroidSideloader.Utilities;
using System;
using System.IO;
using System.Security.Permissions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal static class Program
    {
        private static SettingsManager settings;
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        [SecurityPermission(SecurityAction.Demand, Flags = SecurityPermissionFlag.ControlAppDomain)]
        private static void Main()
        {
            // Handle corrupted user.config files
            bool configFixed = false;
            Exception configException = null;

            try
            {
                // Force settings initialization to trigger any config errors early
                var test = AndroidSideloader.Properties.Settings.Default.FontStyle;
            }
            catch (Exception ex)
            {
                configException = ex;
                // Delete the corrupted config file and retry
                try
                {
                    string configPath = GetUserConfigPath();
                    if (!string.IsNullOrEmpty(configPath) && File.Exists(configPath))
                    {
                        File.Delete(configPath);
                        configFixed = true;
                    }
                }
                catch
                {
                    // If we can't delete it, try to continue anyway
                }
            }

            if (configFixed)
            {
                // Restart the application after fixing config
                Application.Restart();
                return;
            }

            if (configException != null)
            {
                MessageBox.Show(
                    "Settings file is corrupted and could not be repaired automatically.\n\n" +
                    "Please delete this folder and restart the application:\n" +
                    Path.GetDirectoryName(GetUserConfigPath()),
                    "Configuration Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }

            settings = SettingsManager.Instance;
            AppDomain currentDomain = AppDomain.CurrentDomain;
            currentDomain.UnhandledException += new UnhandledExceptionEventHandler(CrashHandler);
            StartOldExecutableCleanup();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            form = new MainForm();
            Application.Run(form);
            //form.Show();
        }

        /// <summary>
        /// Command-line switch the updater passes to the new version, followed by the path of the old EXE to delete.
        /// </summary>
        public const string CleanupOldArg = "--cleanup-old";

        // After a self-update, delete the previous EXE once its process has exited
        private static void StartOldExecutableCleanup()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.FindIndex(args, a => string.Equals(a, CleanupOldArg, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return;
            }
            if (index + 1 >= args.Length)
            {
                _ = Logger.Log($"{CleanupOldArg} given without a path; nothing deleted", LogLevel.WARNING);
                return;
            }

            string target = args[index + 1];
            _ = Task.Run(() => CleanupOldExecutable(target));
        }

        private static void CleanupOldExecutable(string target)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(target);
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Refusing to delete old version '{target}': {ex.Message}", LogLevel.WARNING);
                return;
            }

            // Only an .exe directly inside the app folder, and never the running EXE itself
            string appDir = Application.StartupPath;
            bool directlyInAppDir = SafePaths.IsStrictlyUnder(appDir, fullPath) &&
                string.Equals(Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar),
                              Path.GetFullPath(appDir).TrimEnd(Path.DirectorySeparatorChar),
                              StringComparison.OrdinalIgnoreCase);
            bool isExe = string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase);
            bool isSelf = string.Equals(fullPath, Path.GetFullPath(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase);
            if (!directlyInAppDir || !isExe || isSelf)
            {
                _ = Logger.Log($"Refusing to delete old version '{target}': not another .exe in {appDir}", LogLevel.WARNING);
                return;
            }

            if (!File.Exists(fullPath))
            {
                _ = Logger.Log($"Old version '{fullPath}' is already gone");
                return;
            }

            // The old process may still be exiting, so retry for a few seconds
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                try
                {
                    File.Delete(fullPath);
                    _ = Logger.Log($"Deleted old version '{fullPath}'");
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt == 10)
                    {
                        _ = Logger.Log($"Could not delete old version '{fullPath}': {ex.Message}", LogLevel.WARNING);
                        return;
                    }
                    Thread.Sleep(500);
                }
            }
        }

        private static string GetUserConfigPath()
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string companyName = "Rookie.AndroidSideloader";
                string exeName = "AndroidSideloader.exe_Url_dkp0unsd4fjaabhwwafgfxvvbrerf10b";
                // Must match the assembly version segment that Windows uses for the roaming settings
                // path, so derive it instead of duplicating the literal.
                string version = typeof(Program).Assembly.GetName().Version.ToString();
                return Path.Combine(appData, companyName, exeName, version, "user.config");
            }
            catch
            {
                return null;
            }
        }

        public static MainForm form;

        private static void CrashHandler(object sender, UnhandledExceptionEventArgs args)
        {
            // Capture unhandled exceptions and write to file.
            Exception e = (Exception)args.ExceptionObject;
            string innerExceptionMessage = (e.InnerException != null)
                ? e.InnerException.Message
                : "None";
            string date_time = DateTime.Now.ToString("dddd, MMMM dd @ hh:mmtt (UTC)");
            File.WriteAllText(Sideloader.CrashLogPath, $"Date/Time of crash: {date_time}\nMessage: {e.Message}\nInner Message: {innerExceptionMessage}\nData: {e.Data}\nSource: {e.Source}\nTargetSite: {e.TargetSite}\nStack Trace: \n{e.StackTrace}\n\n\nDebuglog: \n\n\n");
            // If a debuglog exists we append it to the crashlog.
            if (settings != null && File.Exists(settings.CurrentLogPath))
            {
                File.AppendAllText(Sideloader.CrashLogPath, File.ReadAllText($"{settings.CurrentLogPath}"));
            }
        }
    }
}