using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace AndroidSideloader
{
    // Uses Win32 extended-length paths for every filesystem operation. The .NET
    // Framework AppContext switches in App.config allow lexical path handling;
    // \?\ is applied only at the Win32 boundary, where it bypasses MAX_PATH
    // without depending on the machine-wide LongPathsEnabled setting.
    internal static class QuestApkLongPathFile
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private const uint CreateAlways = 2;
        private const uint InvalidFileAttributes = 0xFFFFFFFF;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

        public static string GetFullPath(string path) => Path.GetFullPath(path);

        public static string CreateTemporaryWorkspace()
        {
            string configuredRoot = Environment.GetEnvironmentVariable("ROOKIE_APK_TEMP");
            string root = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredRoot)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RookieTemp")
                : configuredRoot);
            QuestApkLongPathDirectory.CreateDirectory(root);
            string workspace = Path.Combine(root, Guid.NewGuid().ToString("N"));
            QuestApkLongPathDirectory.CreateDirectory(workspace);
            return workspace;
        }

        private static string Extended(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith("\\\\?\\", StringComparison.Ordinal)) return full;
            if (full.StartsWith("\\\\", StringComparison.Ordinal)) return "\\\\?\\UNC\\" + full.Substring(2);
            return "\\\\?\\" + full;
        }

        public static bool Exists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return GetFileAttributesW(Extended(path)) != InvalidFileAttributes;
        }

        public static FileAttributes GetAttributes(string path)
        {
            uint attributes = GetFileAttributesW(Extended(path));
            if (attributes == InvalidFileAttributes) ThrowLastError(path);
            return (FileAttributes)attributes;
        }

        public static long GetLength(string path)
        {
            WIN32_FILE_ATTRIBUTE_DATA data;
            if (!GetFileAttributesExW(Extended(path), 0, out data)) ThrowLastError(path);
            return ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        }

        public static Stream OpenRead(string path) => Open(path, GenericRead, FileMode.Open, FileAccess.Read, FileShare.Read);
        public static Stream Create(string path) => Open(path, GenericWrite, FileMode.Create, FileAccess.Write, FileShare.None);

        private static Stream Open(string path, uint access, FileMode mode, FileAccess fileAccess, FileShare share)
        {
            uint disposition = mode == FileMode.Open ? OpenExisting : CreateAlways;
            SafeFileHandle handle = CreateFileW(Extended(path), access, (uint)share, IntPtr.Zero, disposition, 0, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); ThrowLastError(path); }
            return new FileStream(handle, fileAccess);
        }

        public static string ReadAllText(string path) => ReadAllText(path, Encoding.UTF8);
        public static string ReadAllText(string path, Encoding encoding)
        {
            using (var stream = OpenRead(path)) using (var reader = new StreamReader(stream, encoding ?? Encoding.UTF8, true)) return reader.ReadToEnd();
        }

        public static string[] ReadAllLines(string path)
        {
            var lines = new List<string>();
            using (var stream = OpenRead(path)) using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                while (reader.ReadLine() is string line) lines.Add(line);
            return lines.ToArray();
        }

        public static void WriteAllText(string path, string contents) => WriteAllText(path, contents, new UTF8Encoding(false));
        public static void WriteAllText(string path, string contents, Encoding encoding)
        {
            using (var stream = Create(path)) using (var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(false))) writer.Write(contents ?? string.Empty);
        }

        public static void Copy(string source, string destination) => Copy(source, destination, false);
        public static void Copy(string source, string destination, bool overwrite)
        {
            if (!CopyFileW(Extended(source), Extended(destination), !overwrite)) ThrowLastError(destination);
        }

        public static void Move(string source, string destination)
        {
            if (!MoveFileW(Extended(source), Extended(destination))) ThrowLastError(source);
        }

        public static void Replace(string source, string destination, string backup)
        {
            if (!ReplaceFileW(Extended(destination), Extended(source), string.IsNullOrEmpty(backup) ? null : Extended(backup), 0, IntPtr.Zero, IntPtr.Zero)) ThrowLastError(destination);
        }

        public static void Delete(string path)
        {
            string extended = Extended(path);
            if (!DeleteFileW(extended))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound) return;
                throw new Win32Exception(error, "Could not delete file: " + path);
            }
        }

        public static IEnumerable<string> GetFiles(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly)
        {
            foreach (var item in Enumerate(path, pattern, option, wantDirectories: false)) yield return item;
        }

        public static IEnumerable<string> GetDirectories(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly)
        {
            foreach (var item in Enumerate(path, pattern, option, wantDirectories: true)) yield return item;
        }

        public static string[] GetFileSystemEntries(string path) => Enumerate(path, "*", SearchOption.TopDirectoryOnly, null).ToArray();

        private static IEnumerable<string> Enumerate(string path, string pattern, SearchOption option, bool? wantDirectories)
        {
            string root = Path.GetFullPath(path);
            if (!ExistsDirectory(root)) throw new DirectoryNotFoundException("Directory not found: " + root);
            var matcher = new Regex("^" + Regex.Escape(string.IsNullOrEmpty(pattern) ? "*" : pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                string search = Path.Combine(Extended(current), "*");
                WIN32_FIND_DATA data;
                using (SafeFindHandle handle = FindFirstFileW(search, out data))
                {
                    if (handle.IsInvalid)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != ErrorFileNotFound) throw new Win32Exception(error, "Could not enumerate directory: " + current);
                        continue;
                    }
                    do
                    {
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;
                        bool isDirectory = (data.FileAttributes & FileAttributes.Directory) != 0;
                        string full = Path.Combine(current, name);
                        if ((!wantDirectories.HasValue || isDirectory == wantDirectories.Value) && matcher.IsMatch(name)) yield return full;
                        if (option == SearchOption.AllDirectories && isDirectory && (data.FileAttributes & FileAttributes.ReparsePoint) == 0)
                            pending.Push(full);
                    } while (FindNextFileW(handle, out data));
                    int lastError = Marshal.GetLastWin32Error();
                    if (lastError != 18) throw new Win32Exception(lastError, "Directory enumeration failed: " + current);
                }
            }
        }

        public static void CreateDirectory(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) throw new IOException("A fully qualified directory path is required: " + path);
            if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return;
            string current = root;
            foreach (string part in full.Substring(root.Length).Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!CreateDirectoryW(Extended(current), IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error();
                    if ((error == 183 || error == 80) && ExistsDirectory(current)) continue;
                    throw new Win32Exception(error, "Could not create directory: " + current);
                }
            }
        }

        public static void MoveDirectory(string source, string destination)
        {
            if (!MoveFileW(Extended(source), Extended(destination))) ThrowLastError(source);
        }

        public static void DeleteDirectory(string path, bool recursive)
        {
            string full = Path.GetFullPath(path);
            if (!ExistsDirectory(full)) throw new DirectoryNotFoundException("Directory not found: " + full);
            if (recursive)
            {
                foreach (string entry in GetFileSystemEntries(full))
                {
                    FileAttributes attributes = GetAttributes(entry);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) != 0) RemoveDirectory(entry);
                        else DeleteDirectory(entry, true);
                    }
                    else Delete(entry);
                }
            }
            RemoveDirectory(full);
        }

        private static void RemoveDirectory(string path)
        {
            if (!RemoveDirectoryW(Extended(path))) ThrowLastError(path);
        }

        private static bool ExistsDirectory(string path)
        {
            uint attributes = GetFileAttributesW(Extended(path));
            return attributes != InvalidFileAttributes && (((FileAttributes)attributes & FileAttributes.Directory) != 0);
        }

        private static void ThrowLastError(string path)
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "Filesystem operation failed for: " + path + " (Win32 error " + error + ").");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public FileAttributes FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint Reserved0;
            public uint Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public FileAttributes FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
        }

        private sealed class SafeFindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeFindHandle() : base(true) { }
            protected override bool ReleaseHandle() => FindClose(handle);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFileAttributesW(string fileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetFileAttributesExW(string fileName, int infoLevel, out WIN32_FILE_ATTRIBUTE_DATA data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CopyFileW(string existingFileName, string newFileName, bool failIfExists);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileW(string existingFileName, string newFileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ReplaceFileW(string replacedFileName, string replacementFileName, string backupFileName, uint flags, IntPtr exclude, IntPtr reserved);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool DeleteFileW(string fileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateDirectoryW(string pathName, IntPtr securityAttributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool RemoveDirectoryW(string pathName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFindHandle FindFirstFileW(string fileName, out WIN32_FIND_DATA findFileData);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool FindNextFileW(SafeFindHandle findHandle, out WIN32_FIND_DATA findFileData);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FindClose(IntPtr findHandle);
    }

    internal static class QuestApkLongPathDirectory
    {
        public static bool Exists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try { return (QuestApkLongPathFile.GetAttributes(path) & FileAttributes.Directory) != 0; }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3) { return false; }
        }
        public static void CreateDirectory(string path) => QuestApkLongPathFile.CreateDirectory(path);
        public static void Delete(string path, bool recursive) => QuestApkLongPathFile.DeleteDirectory(path, recursive);
        public static void Move(string source, string destination) => QuestApkLongPathFile.MoveDirectory(source, destination);
        public static string[] GetFiles(string path) => GetFiles(path, "*", SearchOption.TopDirectoryOnly);
        public static string[] GetFiles(string path, string pattern) => GetFiles(path, pattern, SearchOption.TopDirectoryOnly);
        public static string[] GetFiles(string path, string pattern, SearchOption option) => QuestApkLongPathFile.GetFiles(path, pattern, option).ToArray();
        public static string[] GetDirectories(string path) => GetDirectories(path, "*", SearchOption.TopDirectoryOnly);
        public static string[] GetDirectories(string path, string pattern) => GetDirectories(path, pattern, SearchOption.TopDirectoryOnly);
        public static string[] GetDirectories(string path, string pattern, SearchOption option) => QuestApkLongPathFile.GetDirectories(path, pattern, option).ToArray();
        public static string[] GetFileSystemEntries(string path) => QuestApkLongPathFile.GetFileSystemEntries(path);
    }

    internal static class QuestApkLongPathFileAdapter
    {
        public static string GetFullPath(string path) => QuestApkLongPathFile.GetFullPath(path);
        public static bool Exists(string path) => QuestApkLongPathFile.Exists(path);
        public static FileAttributes GetAttributes(string path) => QuestApkLongPathFile.GetAttributes(path);
        public static long GetLength(string path) => QuestApkLongPathFile.GetLength(path);
        public static Stream OpenRead(string path) => QuestApkLongPathFile.OpenRead(path);
        public static Stream Create(string path) => QuestApkLongPathFile.Create(path);
        public static string ReadAllText(string path) => QuestApkLongPathFile.ReadAllText(path);
        public static string[] ReadAllLines(string path) => QuestApkLongPathFile.ReadAllLines(path);
        public static void WriteAllText(string path, string contents) => QuestApkLongPathFile.WriteAllText(path, contents);
        public static void WriteAllText(string path, string contents, Encoding encoding) => QuestApkLongPathFile.WriteAllText(path, contents, encoding);
        public static void Copy(string source, string destination) => QuestApkLongPathFile.Copy(source, destination);
        public static void Copy(string source, string destination, bool overwrite) => QuestApkLongPathFile.Copy(source, destination, overwrite);
        public static void Move(string source, string destination) => QuestApkLongPathFile.Move(source, destination);
        public static void Replace(string source, string destination, string backup) => QuestApkLongPathFile.Replace(source, destination, backup);
        public static void Delete(string path) => QuestApkLongPathFile.Delete(path);
    }
}
