using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AndroidSideloader.Utilities
{
    public class IntegrityException : Exception
    {
        public IntegrityException(string message) : base(message) { }
    }

    /// <summary>
    /// SHA-256 pinning for dependencies downloaded at runtime.
    /// These hashes must match the files served from MainForm.repo / MainForm.dependency_branch
    /// (and rclone's official SHA256SUMS). Update them whenever those files change.
    /// </summary>
    internal static class Integrity
    {
        // Keyed by the remote file name (the name as served, before any local rename)
        private static readonly Dictionary<string, string> PinnedSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // GitHub repo files
            { "Sideloader Launcher.exe", "98bc8cf1c6a59ef70d6431e1e92887984e5b21c8fbc85b4ad23ccc70589c4b1f" },
            { "dependencies.7z",         "0ebbd8178e90420402eca657d10216dc8d707fd89401eaa59d39decc5585a6b4" },
            { "runtimes.7z",             "b613ff8d4fe859c73c8cd2d4dae19aa97a2e0ef43e507c3f005ddbc305e480c8" },

            // 7-Zip 26.06
            { "7z.exe",   "decacebbb5855e69f70874836c69c90a4f589ea7b13772b90c90bd3c61da0edf" },
            { "7z.dll",   "af55cda37bb7c02b9dbc91786e33d2a86095ce83878fe79a820ea9e22ab1e5b1" },
            { "7z64.exe", "dc0493429fe28136fcb177a0e77c9875cbb3b0bff5f2f8eeba4df302e98cef76" },
            { "7z64.dll", "500db9eb17f3c21b729ba41dd02ecfe1823da05028c7e4ba129084cc74cc364e" },

            // rclone 1.76.0 (https://downloads.rclone.org/v1.76.0/SHA256SUMS); also used for the dep\ fallback
            { "rclone-v1.76.0-windows-amd64.zip", "8b4fd2737ade4e70c057ef4a49deb7cffe94b0fb9d7587c189d149823f21a1dc" },
            { "rclone-v1.76.0-windows-386.zip",   "b9c8d062ff61e2addfc31c1981219d90f99e0012cba45b649f728082ad810d5c" },

            // aapt for aarch64 Android, run on the headset (dep\aapt-arm64; details in dep\aapt-arm64.txt).
            // build-tools/aapt from https://github.com/lzhiyong/android-sdk-tools/releases/tag/35.0.2
            // (android-sdk-tools-static-aarch64.zip), Apache-2.0. Static ELF, Android 30, NDK r27b.
            { "aapt-arm64", "9c55e243083139943ecb67909559cbd66d293d55f62069b2dc045e15620b213a" },
        };

        public static string GetPinnedSha256(string remoteFileName)
        {
            return PinnedSha256.TryGetValue(remoteFileName ?? "", out string hash) ? hash : null;
        }

        public static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    _ = sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public static bool VerifySha256(string path, string expectedHex)
        {
            if (string.IsNullOrWhiteSpace(expectedHex) || !File.Exists(path))
            {
                return false;
            }

            return string.Equals(ComputeSha256(path), expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Verifies a freshly downloaded file against the pinned hash for remoteFileName.
        /// On mismatch (or if no hash is pinned) the file is deleted and IntegrityException is thrown.
        /// </summary>
        public static void VerifyPinnedOrDelete(string path, string remoteFileName)
        {
            string expected = GetPinnedSha256(remoteFileName);
            string reason = null;

            if (expected == null)
            {
                reason = $"no pinned SHA-256 for '{remoteFileName}'";
            }
            else if (!File.Exists(path))
            {
                reason = $"downloaded file '{path}' is missing";
            }
            else
            {
                string actual = ComputeSha256(path);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"SHA-256 mismatch for '{remoteFileName}' (expected {expected}, got {actual})";
                }
            }

            if (reason != null)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                _ = Logger.Log($"Integrity check failed: {reason}", LogLevel.ERROR);
                throw new IntegrityException($"Integrity check failed: {reason}");
            }

            _ = Logger.Log($"Integrity check passed for '{remoteFileName}'");
        }
    }
}
