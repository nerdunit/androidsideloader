using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AndroidSideloader.Utilities
{
    /// <summary>
    /// Builds and parses Windows command lines using the CommandLineToArgvW / MSVCRT rules,
    /// so each argument reaches the child process exactly as given.
    /// .NET Framework 4.8 has no ProcessStartInfo.ArgumentList, so use this instead of
    /// string interpolation whenever an argument can contain spaces or quotes.
    /// </summary>
    internal static class ProcessArgs
    {
        /// <summary>
        /// Quotes a single argument for ProcessStartInfo.Arguments.
        /// </summary>
        public static string Quote(string arg)
        {
            if (arg == null) arg = string.Empty;

            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
                return arg;

            var sb = new StringBuilder();
            sb.Append('"');

            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    // Escape all preceding backslashes and the quote itself
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }

            // Backslashes before the closing quote must be doubled
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// Quotes each argument and joins them with spaces.
        /// </summary>
        public static string Join(params string[] args)
        {
            return Join((IEnumerable<string>)args);
        }

        public static string Join(IEnumerable<string> args)
        {
            return string.Join(" ", (args ?? Enumerable.Empty<string>()).Select(Quote));
        }

        /// <summary>
        /// Splits a command line into arguments using the same rules Windows programs use
        /// to parse their own command line (inverse of <see cref="Quote"/>).
        /// Single quotes have no special meaning and are kept as literal characters.
        /// </summary>
        public static List<string> Split(string line)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(line)) return result;

            var current = new StringBuilder();
            bool inQuotes = false;
            bool hasToken = false;
            int i = 0;

            while (i < line.Length)
            {
                char c = line[i];

                if (c == '\\')
                {
                    int start = i;
                    while (i < line.Length && line[i] == '\\') i++;
                    int count = i - start;

                    if (i < line.Length && line[i] == '"')
                    {
                        current.Append('\\', count / 2);
                        if (count % 2 == 1)
                        {
                            current.Append('"');
                            i++;
                        }
                        // even: the quote is handled by the next loop iteration
                    }
                    else
                    {
                        current.Append('\\', count);
                    }
                    hasToken = true;
                    continue;
                }

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    hasToken = true;
                    i++;
                    continue;
                }

                if (!inQuotes && (c == ' ' || c == '\t'))
                {
                    if (hasToken)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                    i++;
                    continue;
                }

                current.Append(c);
                hasToken = true;
                i++;
            }

            if (hasToken)
                result.Add(current.ToString());

            return result;
        }
    }
}
