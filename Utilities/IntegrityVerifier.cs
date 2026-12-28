using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace AndroidSideloader.Utilities
{
    // Thrown when a downloaded dependency's hash does not match what we expect.
    public class IntegrityException : Exception
    {
        public IntegrityException(string message) : base(message) { }
    }

    // Verifies the integrity of runtime-downloaded dependencies (ADB, 7-Zip, the
    // launcher, helper scripts, ...) against known-good SHA-256 hashes.
    //
    // Why this exists: Rookie downloads several executables/scripts at startup
    // instead of shipping them as part of a signed release, and previously did
    // so with zero verification. That "fetch and run an unverified binary"
    // pattern is both a real supply-chain risk (a compromised or tampered
    // upstream file would run on every user's machine unnoticed) and one of
    // the strongest signals antivirus heuristics use to flag a program as a
    // trojan/dropper. Verifying a pinned hash after every download closes
    // both problems at once, without disabling or evading any AV check.
    //
    // How to update a pin: when a dependency is intentionally updated
    // (new 7-Zip build, new launcher release, etc.), download the new file
    // from the exact commit you intend to pin (MainForm.DepsPinnedCommit),
    // compute its SHA-256 (e.g. `certutil -hashfile <file> SHA256` on
    // Windows or `sha256sum <file>` on Linux/macOS), and update both the
    // commit SHA and the matching entry below together. Never update only
    // one of the two.
    public static class IntegrityVerifier
    {
        // Key = logical dependency name, Value = expected SHA-256 (hex, lowercase)
        // for the file as hosted at MainForm.DepsPinnedCommit.
        private static readonly Dictionary<string, string> KnownHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Sideloader Launcher.exe"] = "98bc8cf1c6a59ef70d6431e1e92887984e5b21c8fbc85b4ad23ccc70589c4b1f",
            ["Rookie Offline.cmd"] = "7dd245a6267a6d9500ee6b13a29fbdd80cef9a020162c0e24a228558c58fa092",
            ["CleanupInstall.cmd"] = "b3ac3dc1f31fc857a53a5670740eb9666682f03b0552eb1e4ae4e48a51ddc259",
            ["AddDefenderExceptions.ps1"] = "d33272faa34b9f435a3ae5844e2022d6a70232b42f957e31fa37f6501b12a128",
            ["dependencies.7z"] = "0ebbd8178e90420402eca657d10216dc8d707fd89401eaa59d39decc5585a6b4",
            ["runtimes.7z"] = "b613ff8d4fe859c73c8cd2d4dae19aa97a2e0ef43e507c3f005ddbc305e480c8",
            ["7z.exe"] = "03433a171f2dad077d2cb55a84d966a04e414fe1235e1b9f793d308d680f7852",
            ["7z.dll"] = "8dd93adc6e06cb7a404d259e59b644ad49b69a5d4215de607baf659fabfb2c4c",
            ["7z64.exe"] = "e2ca3ec168ae9c0b4115cd4fe220145ea9b2dc4b6fc79d765e91f415b34d00de",
            ["7z64.dll"] = "882063948d675ee41b5ae68db3e84879350ec81cf88d15b9babf2fa08e332863",

            // rclone fallback archives under dep/ at MainForm.DepsPinnedCommit. Only
            // v1.67.0 exists there today (see the TODO next to this fallback's call
            // site in GetDependencies.downloadRclone) — add the v1.72.1 entries here
            // once dep/ actually has those zips.
            ["rclone-fallback-v1.67.0-windows-amd64"] = "117b99441024607d6043e274c7fcbed64d07ad87347d17dd0a717bdc1c59716b",
            ["rclone-fallback-v1.67.0-windows-386"] = "458413bdd7a85cb8a19a7f955e25ac633fe1513f956b6bc09efd5ca51d44aa8a",
        };

        // Returns the expected hash for a known dependency, or null if we don't
        // have a pin for it (e.g. rclone, which is fetched from downloads.rclone.org
        // and isn't pinned yet — see the TODO in GetDependencies.downloadRclone).
        public static string GetExpectedHash(string logicalName)
        {
            return KnownHashes.TryGetValue(logicalName, out string hash) ? hash : null;
        }

        public static string ComputeSha256(string filePath)
        {
            using (var sha256 = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                byte[] hashBytes = sha256.ComputeHash(stream);
                return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
            }
        }

        // Verifies filePath against the pinned hash for logicalName.
        // Returns true if there is no pin registered for logicalName (nothing to check).
        // Throws IntegrityException (and deletes filePath) if a pin exists and doesn't match.
        public static bool VerifyOrDelete(string filePath, string logicalName)
        {
            string expected = GetExpectedHash(logicalName);
            if (expected == null)
            {
                _ = Logger.Log($"No integrity pin registered for '{logicalName}' — skipping verification", LogLevel.WARNING);
                return true;
            }

            string actual;
            try
            {
                actual = ComputeSha256(filePath);
            }
            catch (Exception ex)
            {
                TryDelete(filePath);
                throw new IntegrityException($"Could not hash '{logicalName}' after download: {ex.Message}");
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(filePath);
                _ = Logger.Log($"Integrity check FAILED for '{logicalName}': expected {expected}, got {actual}", LogLevel.ERROR);
                throw new IntegrityException(
                    $"'{logicalName}' did not match its expected checksum after download and was deleted.\n\n" +
                    "This means either the download was corrupted, or the file served by the source has changed " +
                    "since this build of Rookie was made. Please try again, and if this keeps happening, " +
                    "check for a newer release of Rookie.");
            }

            _ = Logger.Log($"Integrity check passed for '{logicalName}'");
            return true;
        }

        private static void TryDelete(string filePath)
        {
            try { if (File.Exists(filePath)) File.Delete(filePath); } catch { /* best effort */ }
        }
    }
}
