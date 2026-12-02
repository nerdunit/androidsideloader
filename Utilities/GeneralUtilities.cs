using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AndroidSideloader.Utilities
{
    internal class GeneralUtilities
    {
        public static long GetDirectorySize(string folderPath)
        {
            DirectoryInfo di = new DirectoryInfo(folderPath);
            return di.EnumerateFiles("*", SearchOption.AllDirectories).Sum(fi => fi.Length);
        }

        public static string RandomPackageName()
        {
            return $"com.{GeneralUtilities.randomString(rand.Next(3, 8))}.{GeneralUtilities.randomString(rand.Next(3, 8))}";
        }

        private static readonly Random rand = new Random();
        public static string randomString(int length)
        {
            string valid = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
            StringBuilder res = new StringBuilder();

            int randomInteger = rand.Next(0, valid.Length);
            while (0 < length--)
            {
                _ = res.Append(valid[randomInteger]);
                randomInteger = rand.Next(0, valid.Length);
            }
            return res.ToString();
        }

        /// <summary>
        /// Opens a clicked link in the browser, but only if it is an http or https URL.
        /// Link text comes from game notes and messages, so anything else (file:, ms-*, a local path) is refused.
        /// </summary>
        public static void OpenWebLink(string link)
        {
            string text = (link ?? "").Trim();
            if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                text = "https://" + text;
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                _ = Logger.Log($"Refusing to open link that is not http(s): {link}", LogLevel.WARNING);
                return;
            }

            _ = Process.Start(uri.AbsoluteUri);
        }

        /// <summary>
        /// Runs an executable directly (never through cmd.exe) and returns its stdout and stderr.
        /// <paramref name="arguments"/> must already be quoted, e.g. with <see cref="ProcessArgs.Join(string[])"/>.
        /// </summary>
        public static ProcessOutput RunProcess(string fileName, string arguments, string workingDir = null)
        {
            string logcmd = $"{Path.GetFileName(fileName)} {arguments}".Replace(Environment.CurrentDirectory, "CurrentDirectory");
            _ = Logger.Log($"Running: {logcmd}");

            try
            {
                using (var proc = new Process())
                {
                    proc.StartInfo = new ProcessStartInfo
                    {
                        FileName = fileName,
                        Arguments = arguments,
                        WorkingDirectory = string.IsNullOrEmpty(workingDir) ? Environment.CurrentDirectory : workingDir,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    _ = proc.Start();

                    // Read stderr concurrently so a full pipe can't deadlock the child
                    var errorTask = proc.StandardError.ReadToEndAsync();
                    string output = proc.StandardOutput.ReadToEnd();
                    string error = errorTask.Result;
                    proc.WaitForExit();

                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        _ = Logger.Log(error, LogLevel.ERROR);
                    }
                    return new ProcessOutput(output, error);
                }
            }
            catch (Exception ex)
            {
                _ = Logger.Log($"Failed to run {Path.GetFileName(fileName)}: {ex.Message}", LogLevel.ERROR);
                return new ProcessOutput("", $"Exception occurred: {ex.Message}");
            }
        }

        /// <summary>
        /// Output of "aapt dump badging" for an APK, or an empty string if aapt fails.
        /// </summary>
        public static string GetApkBadging(string apkPath)
        {
            return RunProcess(MainForm.aaptPath, ProcessArgs.Join("dump", "badging", apkPath), Environment.CurrentDirectory).Output ?? string.Empty;
        }

        /// <summary>
        /// Package name of an APK (e.g. com.example.game), or an empty string if it can't be read.
        /// </summary>
        public static string GetApkPackageName(string apkPath)
        {
            return ParseApkPackageName(GetApkBadging(apkPath));
        }

        /// <summary>
        /// Package name from "aapt dump badging" output, or an empty string.
        /// </summary>
        public static string ParseApkPackageName(string badging)
        {
            Match m = Regex.Match(badging ?? string.Empty, @"^package:\s+name='([^']+)'", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        /// <summary>
        /// Version code from "aapt dump badging" output, or null if it can't be read.
        /// </summary>
        public static ulong? ParseApkVersionCode(string badging)
        {
            Match m = Regex.Match(badging ?? string.Empty, @"^package:[^\r\n]*\sversionCode='(\d+)'", RegexOptions.Multiline);
            return m.Success && ulong.TryParse(m.Groups[1].Value, out ulong code) ? code : (ulong?)null;
        }

        /// <summary>
        /// Display label of an APK, or an empty string if it can't be read.
        /// Prefers the default label and falls back to the first localised one.
        /// </summary>
        public static string GetApkLabel(string apkPath)
        {
            return ParseApkLabel(GetApkBadging(apkPath));
        }

        /// <summary>
        /// Display label from "aapt dump badging" output (local or on the device), or an empty string.
        /// Prefers the default label and falls back to the first localised one.
        /// </summary>
        public static string ParseApkLabel(string badging)
        {
            badging = badging ?? string.Empty;
            Match m = Regex.Match(badging, @"^application-label:'([^'\r\n]*)'", RegexOptions.Multiline);
            if (!m.Success || string.IsNullOrWhiteSpace(m.Groups[1].Value))
            {
                m = Regex.Match(badging, @"^application-label-[^:\r\n]*:'([^'\r\n]*)'", RegexOptions.Multiline);
            }
            return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
        }
    }
}
