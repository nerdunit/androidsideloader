using AndroidSideloader;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace QuestApkRenamerTests
{
    internal static class Program
    {
        private static int failures;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--check-renamer-settings") return CheckPersistedRenamerSettings();
            Run("package ID syntax", PackageIdSyntax);
            Run("safe package suggestion", PackageSuggestion);
            Run("automatic package ID generation and collisions", AutomaticPackageIds);
            Run("automatic install interception and disabled behavior", AutomaticInstallRouting);
            Run("APK tool cancellation", ApkToolCancellation);
            Run("identity reference boundaries and Java namespaces", ReferenceRewriting);
            Run("manifest component qualification", ManifestComponents);
            Run("OBB name association and renaming", ObbNames);
            Run("native library compatibility detection", NativeLibraries);
            Run("verified older-firmware loader patch", OlderFirmwarePatch);
            Run("Quest navigation entry matches Rookie sidebar styling", QuestNavigationStyle);
            Run("Quest settings expansion and persistence", QuestSettingsExpansion);
            Console.WriteLine(failures == 0 ? "All Quest APK Renamer rule tests passed." : failures + " Quest APK Renamer test(s) failed.");
            return failures == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
        }

        private static void Equal(string expected, string actual)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal)) throw new InvalidOperationException("Expected <" + expected + "> but received <" + actual + ">.");
        }

        private static void True(bool value)
        {
            if (!value) throw new InvalidOperationException("Expected true at test line " + new System.Diagnostics.StackTrace(1, true).GetFrame(0).GetFileLineNumber() + ".");
        }

        private static void False(bool value)
        {
            if (value) throw new InvalidOperationException("Expected false.");
        }

        private static void Throws<T>(Action action) where T : Exception
        {
            try { action(); } catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
        }

        private static void PackageIdSyntax()
        {
            True(QuestApkRenamerRules.IsValidPackageId("com.example.game_2"));
            True(QuestApkRenamerRules.IsValidPackageId("Com.Example.Game"));
            False(QuestApkRenamerRules.IsValidPackageId(""));
            False(QuestApkRenamerRules.IsValidPackageId("com.2example.game"));
            False(QuestApkRenamerRules.IsValidPackageId("com..game"));
            False(QuestApkRenamerRules.IsValidPackageId("com.example.game-pad"));
        }

        private static void PackageSuggestion()
        {
            Equal("com.mr.example.game", QuestApkRenamerRules.SuggestPackageId("com.example.game", "mr"));
            Equal("com.dev.example.game", QuestApkRenamerRules.SuggestPackageId("com.dev.example.game", "dev"));
            Throws<InvalidDataException>(() => QuestApkRenamerRules.SuggestPackageId("bad", "mr"));
            Throws<InvalidDataException>(() => QuestApkRenamerRules.SuggestPackageId("com.example.game", "1bad"));
        }

        private static void AutomaticPackageIds()
        {
            Equal("com.mr.example.game", QuestApkRenamerRules.GenerateUniquePackageId("com.example.game", "mr", "a1b2c3d4", id => false));
            string unique = QuestApkRenamerRules.GenerateUniquePackageId("com.example.game", "mr", "a1b2c3d4", id => id == "com.mr.example.game" || id == "com.mr.example.game.autoa1b2c3d4");
            True(QuestApkRenamerRules.IsValidPackageId(unique));
            True(unique.StartsWith("com.mr.example.game.autoa1b2c3d4", StringComparison.Ordinal));
            string sourceSame = QuestApkRenamerRules.GenerateUniquePackageId("com.example.game", "example", "a1b2c3d4", id => id == "com.example.game.autoa1b2c3d4");
            True(sourceSame.StartsWith("com.example.game.autoa1b2c3d4", StringComparison.Ordinal));
            False(sourceSame.Equals("com.example.game.autoa1b2c3d4", StringComparison.Ordinal));
            Throws<InvalidDataException>(() => QuestApkRenamerRules.GenerateUniquePackageId("com.example.game", "mr", "bad", id => true));
        }

        private static void AutomaticInstallRouting()
        {
            bool originalCalled = false, automaticCalled = false;
            string disabledResult = QuestApkRenamerRules.RouteInstallationAsync(false, true,
                token => { automaticCalled = true; return Task.FromResult("renamed"); },
                token => { originalCalled = true; return Task.FromResult("original"); }, CancellationToken.None).GetAwaiter().GetResult();
            Equal("original", disabledResult); True(originalCalled); False(automaticCalled);
            originalCalled = false;
            string enabledResult = QuestApkRenamerRules.RouteInstallationAsync(true, true,
                token => { automaticCalled = true; return Task.FromResult("renamed"); },
                token => { originalCalled = true; return Task.FromResult("original"); }, CancellationToken.None).GetAwaiter().GetResult();
            Equal("renamed", enabledResult); True(automaticCalled); False(originalCalled);
            originalCalled = false;
            Throws<InvalidOperationException>(() => QuestApkRenamerRules.RouteInstallationAsync(true, true,
                token => Task.FromException<string>(new InvalidOperationException("rewrite failed")),
                token => { originalCalled = true; return Task.FromResult("unsafe fallback"); }, CancellationToken.None).GetAwaiter().GetResult());
            False(originalCalled);
            var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            Throws<OperationCanceledException>(() => QuestApkRenamerRules.RouteInstallationAsync(true, true,
                token => Task.FromResult("renamed"), token => Task.FromResult("original"), cancelled.Token).GetAwaiter().GetResult());
            automaticCalled = false;
            Equal("original", QuestApkRenamerRules.RouteInstallationAsync(true, false,
                token => { automaticCalled = true; return Task.FromResult("renamed"); },
                token => Task.FromResult("original"), CancellationToken.None).GetAwaiter().GetResult());
            False(automaticCalled);
        }

        private static void ApkToolCancellation()
        {
            string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershell)) throw new InvalidOperationException("Windows PowerShell was not available for the process-cancellation simulation.");
            var renamer = typeof(QuestApkRenamerRules).Assembly.GetType("AndroidSideloader.QuestApkRenamer");
            var run = renamer.GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static);
            var cancellation = new CancellationTokenSource();
            Task<string> process = (Task<string>)run.Invoke(null, new object[] { powershell, new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" }, Path.GetTempPath(), (Action<string>)(_ => { }), cancellation.Token, 0 });
            Thread.Sleep(300);
            cancellation.Cancel();
            try { process.GetAwaiter().GetResult(); throw new InvalidOperationException("The simulated APK tool process was not cancelled."); }
            catch (OperationCanceledException) { }
            finally { cancellation.Dispose(); }
        }

        private static void ReferenceRewriting()
        {
            const string input = "com.example.game;com.example.game.provider;com.example.game.ACTION_PLAY;com.example.game.MainActivity;com.example.gamepad;org.foo.com.example.game";
            const string expected = "com.mr.example.game;com.mr.example.game.provider;com.mr.example.game.ACTION_PLAY;com.example.game.MainActivity;com.example.gamepad;org.foo.com.example.game";
            Equal(expected, QuestApkRenamerRules.RewriteIdentityReferences(input, "com.example.game", "com.mr.example.game"));
        }

        private static void ManifestComponents()
        {
            Equal("com.example.game.MainActivity", QuestApkRenamerRules.QualifyComponentName(".MainActivity", "com.example.game"));
            Equal("com.example.game.MainActivity", QuestApkRenamerRules.QualifyComponentName("MainActivity", "com.example.game"));
            Equal("other.package.MainActivity", QuestApkRenamerRules.QualifyComponentName("other.package.MainActivity", "com.example.game"));
        }

        private static void ObbNames()
        {
            Equal("main.123.com.mr.example.game.obb", QuestApkRenamerRules.RenameObbFileName("main.123.com.example.game.obb", "com.example.game", "com.mr.example.game"));
            Equal("patch.pakchunk0.com.mr.example.game.obb", QuestApkRenamerRules.RenameObbFileName("patch.pakchunk0.com.example.game.obb", "com.example.game", "com.mr.example.game"));
            Equal("assets.obb", QuestApkRenamerRules.RenameObbFileName("assets.obb", "com.example.game", "com.mr.example.game"));
            Throws<InvalidDataException>(() => QuestApkRenamerRules.RenameObbFileName("main.1.other.game.obb", "com.example.game", "com.mr.example.game"));
        }

        private static void NativeLibraries()
        {
            string root = Path.Combine(Path.GetTempPath(), "rookie-apk-rule-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                False(QuestApkRenamerRules.HasNativeLibraries(root));
                string library = Path.Combine(root, "lib", "arm64-v8a", "libsample.so");
                Directory.CreateDirectory(Path.GetDirectoryName(library)); File.WriteAllBytes(library, new byte[] { 1, 2, 3 });
                True(QuestApkRenamerRules.HasNativeLibraries(root));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static void OlderFirmwarePatch()
        {
            string root = Path.Combine(Path.GetTempPath(), "rookie-loader-patch-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                string decoded = Path.Combine(root, "decoded"), loader = Path.Combine(decoded, "lib", "arm64-v8a", "libovrplatformloader.so"), replacement = Path.Combine(root, "replacement.so");
                Directory.CreateDirectory(Path.GetDirectoryName(loader)); Directory.CreateDirectory(root);
                File.WriteAllBytes(loader, new byte[] { 1, 2 }); File.WriteAllBytes(replacement, new byte[] { 3, 4, 5 });
                string expected = FileHash(replacement);
                QuestApkRenamerRules.ApplyVerifiedOculusLoaderPatch(decoded, replacement, expected);
                Equal(expected, FileHash(loader));
                False(Directory.GetFiles(Path.GetDirectoryName(loader), "*.patch-*").Any());
                Throws<InvalidDataException>(() => QuestApkRenamerRules.ApplyVerifiedOculusLoaderPatch(decoded, replacement, new string('0', 64)));
                string empty = Path.Combine(root, "no-loader"); Directory.CreateDirectory(empty);
                Throws<InvalidDataException>(() => QuestApkRenamerRules.ApplyVerifiedOculusLoaderPatch(empty, replacement, expected));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static void QuestNavigationStyle()
        {
            var options = typeof(AndroidSideloader.SettingsForm).Assembly.GetType("AndroidSideloader.QuestRenamerSettings").GetProperty("Current", BindingFlags.Static | BindingFlags.Public).GetValue(null);
            var enabledProperty = options.GetType().GetProperty("Enabled");
            bool previousEnabled = (bool)enabledProperty.GetValue(options);
            var mainType = typeof(AndroidSideloader.MainForm);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var main = (AndroidSideloader.MainForm)FormatterServices.GetUninitializedObject(mainType);
            try
            {
                enabledProperty.SetValue(options, true);
                var template = new Button
                {
                    Height = 28,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = System.Drawing.Color.FromArgb(32, 35, 45),
                    ForeColor = System.Drawing.Color.FromArgb(93, 203, 173),
                    Font = new System.Drawing.Font("Microsoft Sans Serif", 10F, System.Drawing.FontStyle.Bold),
                    TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                    Padding = new Padding(30, 0, 0, 0),
                    UseVisualStyleBackColor = false
                };
                template.FlatAppearance.BorderSize = 0;
                template.FlatAppearance.MouseDownBackColor = System.Drawing.Color.FromArgb(47, 51, 65);
                var sidebarContainer = new Panel { Size = new System.Drawing.Size(233, 700) };
                mainType.GetField("settingsButton", flags).SetValue(main, template);
                mainType.GetField("leftNavContainer", flags).SetValue(main, sidebarContainer);
                mainType.GetMethod("InitializeQuestApkRenamerEntry", flags).Invoke(main, null);
                var entry = (Button)mainType.GetField("_questApkRenamerButton", flags).GetValue(main);
                Equal(template.Font.Name, entry.Font.Name);
                Equal(template.Font.Size.ToString(), entry.Font.Size.ToString());
                Equal(template.Font.Style.ToString(), entry.Font.Style.ToString());
                Equal(template.ForeColor.ToArgb().ToString(), entry.ForeColor.ToArgb().ToString());
                Equal(template.BackColor.ToArgb().ToString(), entry.BackColor.ToArgb().ToString());
                Equal(template.TextAlign.ToString(), entry.TextAlign.ToString());
                Equal(template.Padding.ToString(), entry.Padding.ToString());
                Equal(template.Height.ToString(), entry.Height.ToString());
                using (var host = new Form())
                using (var rendered = new System.Drawing.Bitmap(233, 700))
                {
                    host.ClientSize = new System.Drawing.Size(233, 700);
                    host.Controls.Add(sidebarContainer);
                    host.Show(); Application.DoEvents();
                    sidebarContainer.DrawToBitmap(rendered, sidebarContainer.ClientRectangle);
                    True(entry.Visible);
                }
                template.Dispose();
            }
            finally
            {
                enabledProperty.SetValue(options, previousEnabled);
            }
        }

        private static string FileHash(string path)
        {
            using (var stream = File.OpenRead(path)) using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static void QuestSettingsExpansion()
        {
            string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RookieSideloader", "QuestApkRenamer", "settings.json");
            bool hadSettings = File.Exists(settingsPath); byte[] original = hadSettings ? File.ReadAllBytes(settingsPath) : null;
            var programFormField = typeof(AndroidSideloader.SettingsForm).Assembly.GetType("AndroidSideloader.Program").GetField("form", BindingFlags.Static | BindingFlags.Public);
            var previousMain = programFormField.GetValue(null);
            try
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var testMain = (AndroidSideloader.MainForm)FormatterServices.GetUninitializedObject(typeof(AndroidSideloader.MainForm));
                var navButton = new Button();
                typeof(AndroidSideloader.MainForm).GetField("_questApkRenamerButton", flags).SetValue(testMain, navButton);
                programFormField.SetValue(null, testMain);
                using (var form = new AndroidSideloader.SettingsForm())
                {
                    form.Opacity = 0; form.Show(); Application.DoEvents();
                    var toggle = (AndroidSideloader.ToggleSwitch)typeof(AndroidSideloader.SettingsForm).GetField("_questApkRenamerToggle", flags).GetValue(form);
                    var section = (Panel)typeof(AndroidSideloader.SettingsForm).GetField("_questApkRenamerOptions", flags).GetValue(form);
                    var divider = form.Controls.Find("separator1", false).Single();
                    True(divider.Top > toggle.Bottom);
                    toggle.Checked = true; Application.DoEvents();
                    True(section.Visible); True(navButton.Visible);
                    True(divider.Top >= section.Bottom);
                    True(form.AutoScrollMinSize.Height > section.Bottom);
                    var shifted = (System.Collections.Generic.Dictionary<Control, int>)typeof(AndroidSideloader.SettingsForm).GetField("_questShiftTargets", flags).GetValue(form);
                    True(shifted.Keys.All(control => control.Top >= section.Bottom));
                    var settingsType = typeof(AndroidSideloader.SettingsForm).Assembly.GetType("AndroidSideloader.QuestRenamerSettings");
                    var current = settingsType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public).GetValue(null);
                    current.GetType().GetProperty("TutorialSeen").SetValue(current, true);
                    settingsType.GetMethod("Save", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);
                    var renamerType = typeof(AndroidSideloader.SettingsForm).Assembly.GetType("AndroidSideloader.QuestApkRenamerForm");
                    using (var renamer = (Form)Activator.CreateInstance(renamerType, true))
                    {
                        renamer.Opacity = 0; renamer.Show(); Application.DoEvents();
                        toggle.Checked = false; Application.DoEvents();
                        False(navButton.Visible); True(renamer.IsDisposed);
                        toggle.Checked = true; Application.DoEvents();
                        True(navButton.Visible);
                        toggle.Checked = false; Application.DoEvents();
                    }
                    toggle.Checked = true; Application.DoEvents();
                    True(section.Visible);
                    form.Size = new System.Drawing.Size(600, 440); Application.DoEvents();
                    form.AutoScrollPosition = new System.Drawing.Point(0, 220); Application.DoEvents();
                    True(LogicalTop(divider, form) >= LogicalTop(section, form) + section.Height);
                    toggle.Checked = false; Application.DoEvents();
                    False(section.Visible);
                    True(LogicalTop(divider, form) > LogicalTop(toggle, form) + toggle.Height);
                    toggle.Checked = true; Application.DoEvents();
                    True(section.Visible);
                    True(LogicalTop(divider, form) >= LogicalTop(section, form) + section.Height);
                    var autoRename = section.Controls.Find("questOption_AutoRenameBeforeInstall", true).OfType<AndroidSideloader.ToggleSwitch>().Single();
                    autoRename.Checked = true;
                    var patch = section.Controls.Find("questOption_OlderFirmwarePatch", true).OfType<AndroidSideloader.ToggleSwitch>().Single();
                    patch.Checked = true;
                    string enabledSettings = File.ReadAllText(settingsPath);
                    True(enabledSettings.Contains("\"Enabled\": true")); True(enabledSettings.Contains("\"OlderFirmwarePatch\": true"));
                    toggle.Checked = false; Application.DoEvents();
                    False(section.Visible);
                    True(shifted.All(item => LogicalTop(item.Key, form) == item.Value));
                    True(File.ReadAllText(settingsPath).Contains("\"OlderFirmwarePatch\": true"));
                    True(File.ReadAllText(settingsPath).Contains("\"AutoRenameBeforeInstall\": true"));
                    toggle.Checked = true; Application.DoEvents();
                    True(patch.Checked);
                    toggle.Checked = false;
                    var reload = settingsType.GetMethod("Load", BindingFlags.Static | BindingFlags.NonPublic);
                    var persisted = reload.Invoke(null, null);
                    True(!(bool)persisted.GetType().GetProperty("Enabled").GetValue(persisted));
                    True((bool)persisted.GetType().GetProperty("OlderFirmwarePatch").GetValue(persisted));
                    True((bool)persisted.GetType().GetProperty("AutoRenameBeforeInstall").GetValue(persisted));
                    using (var child = Process.Start(new ProcessStartInfo { FileName = Assembly.GetExecutingAssembly().Location, Arguments = "--check-renamer-settings", UseShellExecute = false, CreateNoWindow = true }))
                    {
                        child.WaitForExit(); Equal("0", child.ExitCode.ToString());
                    }
                    using (var restarted = new AndroidSideloader.SettingsForm())
                    {
                        var restartedToggle = (AndroidSideloader.ToggleSwitch)typeof(AndroidSideloader.SettingsForm).GetField("_questApkRenamerToggle", flags).GetValue(restarted);
                        False(restartedToggle.Checked);
                        var restartedSection = (Panel)typeof(AndroidSideloader.SettingsForm).GetField("_questApkRenamerOptions", flags).GetValue(restarted);
                        var restartedPatch = restartedSection.Controls.Find("questOption_OlderFirmwarePatch", true).OfType<AndroidSideloader.ToggleSwitch>().Single();
                        True(restartedPatch.Checked);
                        True(restartedSection.Controls.Find("questOption_AutoRenameBeforeInstall", true).OfType<AndroidSideloader.ToggleSwitch>().Single().Checked);
                    }
                }
            }
            finally
            {
                programFormField.SetValue(null, previousMain);
                if (hadSettings) File.WriteAllBytes(settingsPath, original);
                else if (File.Exists(settingsPath)) File.Delete(settingsPath);
            }
        }

        private static int LogicalTop(Control control, Form form)
        {
            return control.Top - form.AutoScrollPosition.Y;
        }

        private static int CheckPersistedRenamerSettings()
        {
            var settingsType = typeof(AndroidSideloader.SettingsForm).Assembly.GetType("AndroidSideloader.QuestRenamerSettings");
            var options = settingsType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public).GetValue(null);
            bool enabled = (bool)options.GetType().GetProperty("Enabled").GetValue(options);
            bool patch = (bool)options.GetType().GetProperty("OlderFirmwarePatch").GetValue(options);
            bool autoRename = (bool)options.GetType().GetProperty("AutoRenameBeforeInstall").GetValue(options);
            return !enabled && patch && autoRename ? 0 : 1;
        }
    }
}
