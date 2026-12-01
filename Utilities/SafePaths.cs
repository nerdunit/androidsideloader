using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AndroidSideloader.Utilities
{
    public class UnsafePathException : Exception
    {
        public UnsafePathException(string message) : base(message) { }
        public UnsafePathException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Validation and containment helpers for names and paths that come from
    /// untrusted sources (mirror metadata, remote listings, dropped files, APKs).
    /// </summary>
    internal static class SafePaths
    {
        private const int MaxNameLength = 200;

        private static readonly char[] ForbiddenNameChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

        private static readonly string[] ReservedDeviceNames =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly Regex PackageNameRegex =
            new Regex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

        /// <summary>
        /// True if <paramref name="name"/> is a single, plain file or folder name:
        /// no separators, drive letters, wildcards, quotes, control characters,
        /// "." / "..", trailing dot/space, or reserved device names.
        /// </summary>
        public static bool IsSafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name.Length > MaxNameLength) return false;
            if (name == "." || name == "..") return false;
            if (name.EndsWith(".") || name.EndsWith(" ")) return false;
            if (name.StartsWith(" ")) return false;
            if (name.IndexOfAny(ForbiddenNameChars) >= 0) return false;
            if (name.Any(char.IsControl)) return false;

            string stem = name.Split('.')[0].TrimEnd();
            if (ReservedDeviceNames.Any(r => string.Equals(r, stem, StringComparison.OrdinalIgnoreCase)))
                return false;

            return true;
        }

        /// <summary>
        /// True if <paramref name="packageName"/> is a well-formed Android package name
        /// (e.g. com.example.game). Safe to embed in adb shell commands and paths.
        /// </summary>
        public static bool IsValidPackageName(string packageName)
        {
            return !string.IsNullOrEmpty(packageName)
                && packageName.Length <= 255
                && PackageNameRegex.IsMatch(packageName);
        }

        /// <summary>
        /// Turns an untrusted display name (game title, APK label, device codename) into a plain
        /// file name: forbidden and control characters become '_', leading/trailing spaces and
        /// trailing dots are removed, and the length is capped. Returns <paramref name="fallback"/>
        /// if the result still isn't a safe name.
        /// </summary>
        public static string ToSafeName(string name, string fallback = "unnamed")
        {
            if (string.IsNullOrEmpty(name)) return fallback;

            var chars = name.Select(c => char.IsControl(c) || ForbiddenNameChars.Contains(c) ? '_' : c).ToArray();
            string cleaned = new string(chars).Trim();
            if (cleaned.Length > MaxNameLength) cleaned = cleaned.Substring(0, MaxNameLength);
            cleaned = cleaned.TrimEnd('.', ' ');

            return IsSafeName(cleaned) ? cleaned : fallback;
        }

        /// <summary>
        /// Combines <paramref name="baseDir"/> and <paramref name="child"/> and returns the full path,
        /// throwing <see cref="UnsafePathException"/> unless the result is strictly inside baseDir.
        /// </summary>
        public static string CombineUnder(string baseDir, string child)
        {
            if (string.IsNullOrWhiteSpace(baseDir))
                throw new UnsafePathException("Base directory is empty.");
            if (string.IsNullOrWhiteSpace(child))
                throw new UnsafePathException($"Empty path component under '{baseDir}'.");

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(baseDir, child));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw new UnsafePathException($"Invalid path component '{child}'.", ex);
            }

            if (!IsStrictlyUnder(baseDir, full))
                throw new UnsafePathException($"Path '{child}' escapes '{baseDir}'.");

            return full;
        }

        /// <summary>
        /// True if <paramref name="path"/> resolves to a location strictly inside
        /// <paramref name="baseDir"/> (never equal to it). Returns false on any invalid path.
        /// </summary>
        public static bool IsStrictlyUnder(string baseDir, string path)
        {
            if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                string fullBase = NormalizeDir(baseDir);
                string fullPath = NormalizeDir(path);

                // Drive roots (e.g. "D:\") already end with a separator
                string prefix = fullBase.EndsWith(Path.DirectorySeparatorChar.ToString())
                    ? fullBase
                    : fullBase + Path.DirectorySeparatorChar;

                return fullPath.Length > prefix.Length
                    && fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return false;
            }
        }

        /// <summary>
        /// Full path with trailing separators removed (drive roots keep their separator, e.g. "C:\").
        /// </summary>
        public static string NormalizeDir(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static bool PathsEqual(string a, string b)
        {
            try
            {
                return string.Equals(NormalizeDir(a), NormalizeDir(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return false;
            }
        }
    }
}
