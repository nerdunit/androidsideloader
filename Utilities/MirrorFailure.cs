namespace AndroidSideloader.Utilities
{
    /// <summary>
    /// Remembers the last mirror (rclone) failure and turns it into a message
    /// the user can act on, instead of a generic "server not reachable".
    /// </summary>
    internal static class MirrorFailure
    {
        private const string MsgAccessDenied =
            "Mirror refused access — check the mirror credentials and permissions";
        private const string MsgQuota =
            "All mirrors are over quota — try again later or provide another config";
        private const string MsgUnreachable =
            "Config server is not reachable — check URL and your connection";
        private const string MsgNotFound =
            "Mirror content not found — the config may be outdated";
        private const string MsgGeneric =
            "Could not load the game list from any mirror — see debuglog.txt";

        private static volatile string _lastError;

        /// <summary>Stores the raw rclone error output of the latest failure.</summary>
        public static void Record(string rcloneError)
        {
            if (!string.IsNullOrWhiteSpace(rcloneError))
            {
                _lastError = rcloneError;
            }
        }

        /// <summary>Forgets the stored failure (e.g. after a new config is loaded).</summary>
        public static void Clear()
        {
            _lastError = null;
        }

        /// <summary>Describes the latest recorded failure.</summary>
        public static string Describe()
        {
            return Describe(_lastError);
        }

        /// <summary>Maps raw rclone error output to a user-facing message.</summary>
        public static string Describe(string rcloneError)
        {
            if (string.IsNullOrWhiteSpace(rcloneError))
            {
                return MsgGeneric;
            }

            string err = rcloneError.ToLowerInvariant();

            if (ContainsAny(err, "403 forbidden", "http error: 403", "401 unauthorized", "http error: 401"))
            {
                return MsgAccessDenied;
            }

            if (ContainsAny(err, "context deadline exceeded", "client.timeout exceeded"))
            {
                return MsgUnreachable;
            }

            if (ContainsAny(err, "quota", "exceeded"))
            {
                return MsgQuota;
            }

            if (ContainsAny(err, "no such host", "dial tcp", "i/o timeout", "timeout awaiting",
                "connection refused", "actively refused", "network is unreachable"))
            {
                return MsgUnreachable;
            }

            if (ContainsAny(err, "404 not found", "http error: 404", "directory not found"))
            {
                return MsgNotFound;
            }

            return MsgGeneric;
        }

        private static bool ContainsAny(string text, params string[] needles)
        {
            foreach (string needle in needles)
            {
                if (text.Contains(needle))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
