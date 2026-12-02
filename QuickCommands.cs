using AndroidSideloader.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AndroidSideloader
{
    /// <summary>
    /// A labelled one-click adb command for the ADB command window.
    /// Args go to adb.exe as a list (never through cmd.exe); for "shell" the second arg is one device-side command string.
    /// </summary>
    internal sealed class QuickCommand
    {
        public string Category { get; }
        public string Label { get; }
        public string Tooltip { get; }
        public string[] Args { get; }
        // Shown in a Yes/No prompt before running; null runs without asking
        public string Confirm { get; set; }
        // False for host-side commands that work without a headset
        public bool NeedsDevice { get; set; } = true;
        // Turns adb's stdout into the text shown to the user; null shows it as is
        public Func<string, string> FormatOutput { get; set; }

        public QuickCommand(string category, string label, string tooltip, params string[] args)
        {
            Category = category;
            Label = label;
            Tooltip = tooltip;
            Args = args;
        }
    }

    /// <summary>
    /// A quick command the user saved, kept in settings.json. Command is the full line as typed, starting with "adb".
    /// </summary>
    public sealed class CustomQuickCommand
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Command { get; set; }
    }

    internal static class QuickCommands
    {
        public const string StorePackage = "com.oculus.store";

        public const int MaxCustomCommands = 50;
        public const int MaxCustomLabelLength = 40;
        public const int MaxCustomCommandLength = 2000;

        private const string DebugPropNote = "\n\nA debug setting: it resets on reboot, and only some apps respect it.";
        private const string ObbRoot = "/sdcard/Android/obb";

        // Category order follows the list below
        public static readonly IReadOnlyList<QuickCommand> All = new List<QuickCommand>
        {
            // PERFORMANCE
            Shell("PERFORMANCE", "CPU 4", "Sets the CPU level to 4 (highest)." + DebugPropNote,
                "setprop debug.oculus.cpuLevel 4"),
            Shell("PERFORMANCE", "GPU 4", "Sets the GPU level to 4 (highest)." + DebugPropNote,
                "setprop debug.oculus.gpuLevel 4"),
            Shell("PERFORMANCE", "CPU/GPU AUTO", "Sets the CPU and GPU levels back to 0 (automatic).",
                "setprop debug.oculus.cpuLevel 0; setprop debug.oculus.gpuLevel 0"),
            Shell("PERFORMANCE", "72 Hz", "Sets the refresh rate to 72 Hz." + DebugPropNote,
                "setprop debug.oculus.refreshRate 72"),
            Shell("PERFORMANCE", "90 Hz", "Sets the refresh rate to 90 Hz." + DebugPropNote,
                "setprop debug.oculus.refreshRate 90"),
            Shell("PERFORMANCE", "120 Hz", "Sets the refresh rate to 120 Hz." + DebugPropNote,
                "setprop debug.oculus.refreshRate 120"),
            Shell("PERFORMANCE", "RESET GFX STATS", "Clears SurfaceFlinger's frame-latency statistics.",
                "dumpsys SurfaceFlinger --latency-clear"),

            // DISPLAY
            Shell("DISPLAY", "RES DEFAULT", "Sets the eye-texture size back to 0 × 0 (the app's own default).",
                "setprop debug.oculus.textureWidth 0; setprop debug.oculus.textureHeight 0"),
            Texture("Q2 NATIVE", "Quest 2 native", 1832, 1920),
            Texture("Q2 HIGH", "Quest 2 high", 2368, 2464),
            Texture("Q3 NATIVE", "Quest 3 native", 2064, 2208),
            Texture("Q3 HIGH", "Quest 3 high", 2688, 2880),
            Shell("DISPLAY", "FFR OFF", "Turns fixed foveated rendering off." + DebugPropNote,
                "setprop debug.oculus.foveation.level 0; setprop debug.oculus.foveation.dynamic 0"),
            Shell("DISPLAY", "FFR LOW", "Sets fixed foveated rendering to low, dynamic." + DebugPropNote,
                "setprop debug.oculus.foveation.level 1; setprop debug.oculus.foveation.dynamic 1"),
            Shell("DISPLAY", "FFR HIGH", "Sets fixed foveated rendering to high, dynamic." + DebugPropNote,
                "setprop debug.oculus.foveation.level 3; setprop debug.oculus.foveation.dynamic 1"),

            // MTP
            WithConfirm(Shell("MTP", "MTP ON", "Switches the USB mode to MTP (file transfer).",
                "svc usb setFunctions mtp"), UsbModeConfirm),
            WithConfirm(Shell("MTP", "MTP OFF", "Switches the USB mode to none (MTP off).",
                "svc usb setFunctions none"), UsbModeConfirm),

            // UPDATES (OS updates use the Disable/Enable OS Updates button above)
            Shell("UPDATES", "BLOCK STORE", $"Disables the Store app ({StorePackage}).",
                "pm disable-user --user 0 " + StorePackage),
            Shell("UPDATES", "UNBLOCK STORE", $"Enables the Store app ({StorePackage}) again.",
                "pm enable " + StorePackage),

            // SYSTEM
            WithConfirm(Shell("SYSTEM", "REBOOT", "Reboots the headset.", "reboot"),
                "Reboot the headset?"),
            WithConfirm(Shell("SYSTEM", "BOOTLOADER", "Reboots the headset into the bootloader.", "reboot bootloader"),
                "Reboot the headset into the bootloader?\n\nUse the headset's volume and power buttons to leave it."),
            WithConfirm(Shell("SYSTEM", "RECOVERY", "Reboots the headset into recovery.", "reboot recovery"),
                "Reboot the headset into recovery?\n\nUse the headset's volume and power buttons to leave it."),
            Shell("SYSTEM", "BATTERY", "Shows the battery state.", "dumpsys battery"),
            Shell("SYSTEM", "STORAGE", "Shows free space on the headset's storage.", "df -h /sdcard"),
            Shell("SYSTEM", "WIFI INFO", "Shows the first lines of the Wi-Fi state.", "dumpsys wifi | head -40"),
            new QuickCommand("SYSTEM", "IP ADDR", "Shows the headset's Wi-Fi IPv4 address.",
                "shell", "ip -4 addr show wlan0") { FormatOutput = FormatWlanAddress },
            Shell("SYSTEM", "PROXIMITY OFF",
                "Turns the proximity sensor off, so the display stays on when the headset isn't worn.\nUndo with PROXIMITY ON or a reboot.",
                "am broadcast -a com.oculus.vrpowermanager.prox_close"),
            Shell("SYSTEM", "PROXIMITY ON",
                "Turns the proximity sensor back on (ends PROXIMITY OFF).",
                "am broadcast -a com.oculus.vrpowermanager.automation_disable"),
            WithConfirm(Shell("SYSTEM", "REVERT UI",
                "Clears the data of the Quest home shell (com.oculus.vrshell).\nOn some OS versions this brings back the pre-Navigator UI.",
                "pm clear com.oculus.vrshell"),
                "Clear all data of the Quest home shell (com.oculus.vrshell)?\n\n" +
                "Its layout and settings are reset. On some OS versions this brings back the pre-Navigator UI."),

            // PACKAGES
            Shell("PACKAGES", "LIST 3RD-PARTY", "Lists installed third-party packages.", "pm list packages -3"),
            Shell("PACKAGES", "LIST ALL", "Lists all installed packages.", "pm list packages"),
            Shell("PACKAGES", "CURRENT APP", "Shows which app has focus.",
                "dumpsys window | grep -E 'mCurrentFocus|mFocusedApp'"),

            // MAINTENANCE (read-only: lists files, deletes nothing)
            new QuickCommand("MAINTENANCE", "STALE OBB SCAN",
                $"Lists apps in {ObbRoot} with more than one main or patch OBB (old versions left behind).\nRead-only: nothing is deleted.",
                "shell", $"find {ObbRoot} -mindepth 2 -maxdepth 2 -type f -name '*.obb'") { FormatOutput = FormatStaleObbs },

            // WIRELESS (host-side adb commands, not shell)
            WithConfirm(new QuickCommand("WIRELESS", "TCPIP 5555",
                "Restarts the headset's adb in TCP/IP mode on port 5555 (until it reboots).",
                "tcpip", "5555"),
                "Restart the headset's adb in TCP/IP mode on port 5555?\n\n" +
                "The USB adb connection restarts. Until the headset reboots, other computers on your network " +
                "can ask for adb access (the headset still asks you to allow them)."),
            new QuickCommand("WIRELESS", "DEVICES", "Lists the devices adb can see.", "devices", "-l")
            {
                NeedsDevice = false
            },
        };

        private const string UsbModeConfirm =
            "Change the headset's USB mode?\n\nOn some setups this drops the ADB connection until you reconnect the cable.";

        private static QuickCommand Shell(string category, string label, string tooltip, string deviceCommand)
        {
            return new QuickCommand(category, label, tooltip, "shell", deviceCommand);
        }

        private static QuickCommand Texture(string label, string description, int width, int height)
        {
            return Shell("DISPLAY", label, $"Sets the eye-texture size to {width} × {height} ({description})." + DebugPropNote,
                $"setprop debug.oculus.textureWidth {width}; setprop debug.oculus.textureHeight {height}");
        }

        private static QuickCommand WithConfirm(QuickCommand command, string confirm)
        {
            command.Confirm = confirm;
            return command;
        }

        /// <summary>
        /// Checks a label and command for a custom quick command. Returns null if both are fine, else the reason.
        /// </summary>
        internal static string ValidateCustom(string label, string command)
        {
            string error = ValidateCustomShape(label, command);
            return error ?? (ADB.ParseAdbCommandLine(command.Trim(), out _, out string parseError) ? null : parseError);
        }

        // The checks that don't need ADB. SettingsManager.Load uses only these: ADB's static
        // initializer reads SettingsManager.Instance, so calling ADB while settings load would re-enter it.
        private static string ValidateCustomShape(string label, string command)
        {
            label = label?.Trim() ?? "";
            command = command?.Trim() ?? "";
            if (label.Length == 0)
            {
                return "Enter a label.";
            }
            if (label.Length > MaxCustomLabelLength)
            {
                return $"The label is longer than {MaxCustomLabelLength} characters.";
            }
            if (label.Any(char.IsControl))
            {
                return "The label contains control characters.";
            }
            if (command.Length == 0)
            {
                return "Enter a command.";
            }
            if (command.Length > MaxCustomCommandLength)
            {
                return $"The command is longer than {MaxCustomCommandLength} characters.";
            }
            return null;
        }

        /// <summary>
        /// Cleans the custom commands loaded from settings.json: drops null, empty or over-long entries,
        /// gives each a unique id, and keeps at most MaxCustomCommands. A command that doesn't parse
        /// is kept and refused with the parse error when clicked.
        /// </summary>
        internal static CustomQuickCommand[] SanitizeCustom(IEnumerable<CustomQuickCommand> commands)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<CustomQuickCommand>();
            foreach (CustomQuickCommand command in commands ?? Enumerable.Empty<CustomQuickCommand>())
            {
                if (result.Count >= MaxCustomCommands)
                {
                    break;
                }
                if (command == null || ValidateCustomShape(command.Label, command.Command) != null)
                {
                    continue;
                }

                string id = command.Id?.Trim();
                if (string.IsNullOrEmpty(id) || !ids.Add(id))
                {
                    id = Guid.NewGuid().ToString("N");
                    _ = ids.Add(id);
                }
                result.Add(new CustomQuickCommand { Id = id, Label = command.Label.Trim(), Command = command.Command.Trim() });
            }
            return result.ToArray();
        }

        /// <summary>
        /// The prompt for a custom command that matches one of the risky built-ins (reboot, pm clear,
        /// USB mode, tcpip), or null to run it without asking.
        /// </summary>
        internal static string ConfirmForCustom(IList<string> args)
        {
            string line = ProcessArgs.Join(args);
            string reason =
                Regex.IsMatch(line, @"\breboot\b") ? "It reboots the headset." :
                Regex.IsMatch(line, @"\bpm\s+clear\b") ? "It clears all data of an app." :
                Regex.IsMatch(line, @"\bsetFunctions\b") ? "It changes the USB mode, which can drop the ADB connection." :
                Regex.IsMatch(line, @"\btcpip\b") ? "It restarts the headset's adb in TCP/IP mode." :
                null;
            return reason == null ? null : $"Run this command?\n\nadb {line}\n\n{reason}";
        }

        // Parses "inet 192.168.1.20/24 ..." rather than relying on a column position
        internal static string FormatWlanAddress(string output)
        {
            Match match = Regex.Match(output ?? "", @"\binet\s+(\d{1,3}(?:\.\d{1,3}){3})/");
            return match.Success
                ? "Headset Wi-Fi IP address: " + match.Groups[1].Value
                : "No IPv4 address found on wlan0. Is the headset connected to Wi-Fi?";
        }

        // Groups the find output by app folder and reports folders with more than one main or patch OBB
        internal static string FormatStaleObbs(string output)
        {
            var byFolder = (output ?? "")
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith(ObbRoot + "/", StringComparison.Ordinal))
                .Select(line => line.Substring(ObbRoot.Length + 1).Split(new[] { '/' }, 2))
                .Where(parts => parts.Length == 2)
                .GroupBy(parts => parts[0], parts => parts[1], StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            var report = new StringBuilder();
            foreach (var folder in byFolder)
            {
                int mains = folder.Count(f => f.StartsWith("main.", StringComparison.OrdinalIgnoreCase));
                int patches = folder.Count(f => f.StartsWith("patch.", StringComparison.OrdinalIgnoreCase));
                if (mains <= 1 && patches <= 1)
                {
                    continue;
                }
                _ = report.AppendLine($"{folder.Key}: {mains} main, {patches} patch");
                foreach (string file in folder.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    _ = report.AppendLine("    " + file);
                }
            }

            return report.Length == 0
                ? "No app has more than one main or patch OBB. Nothing was deleted."
                : "Apps with more than one main or patch OBB (nothing was deleted):\r\n\r\n" + report.ToString().TrimEnd();
        }
    }
}
