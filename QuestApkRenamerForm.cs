using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    internal sealed class QuestApkRenamerForm : Form
    {
        private readonly TabControl tabs = new TabControl();
        private readonly Button cancelAll = new Button();
        private readonly TextBox source = new TextBox();
        private readonly TextBox target = new TextBox();
        private readonly TextBox output = new TextBox();
        private readonly TextBox appName = new TextBox();
        private readonly RichTextBox log = new RichTextBox();
        private readonly ProgressBar progress = new ProgressBar();
        private readonly Label status = new Label();
        private readonly ListBox queue = new ListBox();
        private readonly ListBox library = new ListBox();
        private readonly Dictionary<string, RenamerResult> built = new Dictionary<string, RenamerResult>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource cancellation;
        private bool operationBusy;
        private ApkInspection inspected;

        private readonly TextBox tag = new TextBox();
        private readonly TextBox outputFolder = new TextBox();
        private readonly TextBox javaPath = new TextBox();
        private readonly TextBox apktoolPath = new TextBox();
        private readonly TextBox signerPath = new TextBox();
        private readonly TextBox keytoolPath = new TextBox();
        private readonly TextBox suffix = new TextBox();
        private readonly CheckBox copyObbs = new CheckBox();
        private readonly CheckBox verify = new CheckBox();
        private readonly CheckBox displayName = new CheckBox();
        private readonly CheckBox javaRename = new CheckBox();
        private readonly CheckBox replaceSource = new CheckBox();
        private readonly CheckBox deleteAfterInstall = new CheckBox();
        private readonly CheckBox olderFirmwarePatch = new CheckBox();
        private readonly CheckBox automaticPreflight = new CheckBox();
        private readonly CheckBox keyBackupReminder = new CheckBox();

        public QuestApkRenamerForm()
        {
            Text = "Quest APK Renamer"; Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Width = 1040; Height = 760; MinimumSize = new Size(850, 620); StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(25, 28, 35); ForeColor = Color.White; Font = new Font("Segoe UI", 9F);
            tabs.Dock = DockStyle.Fill; tabs.Padding = new Point(12, 6); tabs.SelectedIndexChanged += (s, e) => { if (tabs.SelectedTab != null && tabs.SelectedTab.Text == "Settings") LoadOptions(); };
            Controls.Add(tabs);
            var operationBar = new Panel { Dock = DockStyle.Top, Height = 42, BackColor = Color.FromArgb(20, 24, 29) };
            cancelAll.Text = "Cancel active operation"; cancelAll.Width = 170; cancelAll.Height = 30; cancelAll.Location = new Point(8, 6); cancelAll.FlatStyle = FlatStyle.Flat; cancelAll.BackColor = Color.FromArgb(50, 55, 65); cancelAll.ForeColor = ForeColor;
            cancelAll.Click += (s, e) => cancellation?.Cancel(); operationBar.Controls.Add(cancelAll); Controls.Add(operationBar); operationBar.BringToFront();
            BuildWorkspace(); BuildInspector(); BuildBulk(); BuildLibrary(); BuildIdentity(); BuildSettings();
            LoadOptions();
            FormClosing += (s, e) => { if (cancellation != null) cancellation.Cancel(); };
            if (!QuestRenamerSettings.Current.TutorialSeen) ShowQuickStart();
        }

        private TabPage Page(string title)
        {
            var page = new TabPage(title) { BackColor = BackColor, ForeColor = ForeColor, Padding = new Padding(12) }; tabs.TabPages.Add(page); return page;
        }

        private Button Button(string text, int width = 130)
        {
            return new Button { Text = text, Width = width, Height = 32, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(50, 55, 65), ForeColor = Color.White, Margin = new Padding(4) };
        }

        private TextBox Input(string value = "") => new TextBox { Text = value, BackColor = Color.FromArgb(18, 20, 25), ForeColor = ForeColor, BorderStyle = BorderStyle.FixedSingle, Dock = DockStyle.Fill };

        private static TableLayoutPanel CreateTable(Control parent, int columns = 2)
        {
            var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = 0, AutoScroll = true, Padding = new Padding(6) };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145)); table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); parent.Controls.Add(table); return table;
        }

        private void BuildWorkspace()
        {
            var page = Page("Renamer");
            var table = CreateTable(page); table.ColumnStyles[0].Width = 105;
            AddRow(table, "APK / folder", source, RowButtons(("Browse APK", () => BrowseSource(false)), ("Browse folder", () => BrowseSource(true))));
            AddRow(table, "New package ID", target, RowButtons(("Suggest", Suggest), ("Inspect", async () => await InspectCurrent())));
            AddRow(table, "Output folder", output, RowButtons(("Browse", BrowseOutput)));
            AddRow(table, "Application label", appName);
            var action = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            var buildButton = Button("Build renamed copy", 170); buildButton.Click += async (s, e) => await BuildOne(); action.Controls.Add(buildButton);
            var installButton = Button("Install to connected Quest", 210); installButton.Click += async (s, e) => await InstallCurrent(); action.Controls.Add(installButton);
            var retryData = Button("Retry OBB / game data", 170); retryData.Click += async (s, e) => await RetryDataTransfers(); action.Controls.Add(retryData);
            var cancelButton = Button("Cancel", 90); cancelButton.Click += (s, e) => cancellation?.Cancel(); action.Controls.Add(cancelButton);
            AddRow(table, "Actions", action);
            progress.Dock = DockStyle.Fill; progress.Height = 18; AddRow(table, "Progress", progress);
            status.Text = "Ready"; status.Dock = DockStyle.Fill; status.AutoSize = true; AddRow(table, "Status", status);
            log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BackColor = Color.FromArgb(15, 17, 20); log.ForeColor = Color.Gainsboro; log.DetectUrls = false;
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); table.Controls.Add(log, 0, table.RowCount); table.SetColumnSpan(log, 2); table.RowCount++;
            if (!string.IsNullOrWhiteSpace(QuestRenamerSettings.Current.LastSourceFolder)) source.Text = QuestRenamerSettings.Current.LastSourceFolder;
        }

        private void BuildInspector()
        {
            var page = Page("Inspector"); var panel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); page.Controls.Add(panel);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill }; var inspect = Button("Inspect selected APK", 180); inspect.Click += async (s, e) => await InspectCurrent(); actions.Controls.Add(inspect); panel.Controls.Add(actions, 0, 0);
            var details = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.FromArgb(15, 17, 20), ForeColor = Color.Gainsboro, Font = new Font("Consolas", 9F) }; details.Name = "inspectorDetails"; panel.Controls.Add(details, 0, 1);
            var preview = Button("Preview package changes", 205); preview.Click += async (s, e) => { await InspectCurrent(); if (inspected != null) AppendInspectorPreview(details); }; panel.Controls.Add(preview, 0, 2);
        }

        private void BuildBulk()
        {
            var page = Page("Bulk queue"); var panel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 45)); page.Controls.Add(panel);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
            var addFiles = Button("Add APKs", 110); addFiles.Click += (s, e) => AddQueueFiles(); actions.Controls.Add(addFiles);
            var addFolder = Button("Add game folders", 145); addFolder.Click += (s, e) => AddQueueFolders(); actions.Controls.Add(addFolder);
            var run = Button("Process queue", 135); run.Click += async (s, e) => await ProcessQueue(); actions.Controls.Add(run);
            var install = Button("Install selected", 135); install.Click += async (s, e) => await InstallSelectedQueueItem(); actions.Controls.Add(install);
            var retry = Button("Retry failed", 115); retry.Click += async (s, e) => await RetryQueue(); actions.Controls.Add(retry);
            var cancel = Button("Cancel", 85); cancel.Click += (s, e) => cancellation?.Cancel(); actions.Controls.Add(cancel);
            panel.Controls.Add(actions, 0, 0); queue.Dock = DockStyle.Fill; queue.BackColor = Color.FromArgb(15, 17, 20); queue.ForeColor = ForeColor; panel.Controls.Add(queue, 0, 1);
            var overall = new ProgressBar { Dock = DockStyle.Fill }; panel.Controls.Add(overall, 0, 2); overall.Name = "bulkProgress";
        }

        private void BuildLibrary()
        {
            var page = Page("Quest library"); var panel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 }; panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); page.Controls.Add(panel);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill }; var refresh = Button("Refresh installed apps", 175); refresh.Click += async (s, e) => await RefreshLibrary(); actions.Controls.Add(refresh);
            var update = Button("Use selected package ID", 180); update.Click += (s, e) => { if (library.SelectedItem != null) target.Text = library.SelectedItem.ToString().Split(' ')[0]; }; actions.Controls.Add(update);
            panel.Controls.Add(actions, 0, 0); library.Dock = DockStyle.Fill; library.BackColor = Color.FromArgb(15, 17, 20); library.ForeColor = ForeColor; panel.Controls.Add(library, 0, 1);
        }

        private void BuildIdentity()
        {
            var page = Page("Signing identities"); var panel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
            var export = Button("Export identity", 130); export.Click += (s, e) => ExportIdentity(); panel.Controls.Add(export);
            var import = Button("Import identity", 130); import.Click += (s, e) => ImportIdentity(); panel.Controls.Add(import);
            var remove = Button("Remove identity", 130); remove.Click += (s, e) => RemoveIdentity(); panel.Controls.Add(remove);
            var note = new Label { AutoSize = true, MaximumSize = new Size(900, 0), Text = "Signing keys are generated per renamed package and kept in the current Windows user profile. Losing a key prevents Android from updating an installation signed with it. Export private .qarlib backups and store them securely.", ForeColor = Color.Gainsboro, Padding = new Padding(8) };
            page.Controls.Add(note); page.Controls.Add(panel); page.Controls.SetChildIndex(panel, 0);
        }

        private void BuildSettings()
        {
            var page = Page("Settings"); var table = CreateTable(page); table.ColumnStyles[0].Width = 210;
            AddRow(table, "Suggested package tag", tag); AddRow(table, "Default output directory", PathField(outputFolder));
            AddRow(table, "Java executable", PathField(javaPath)); AddRow(table, "Apktool JAR", PathField(apktoolPath));
            AddRow(table, "APK signer JAR", PathField(signerPath)); AddRow(table, "Java keytool", PathField(keytoolPath));
            AddRow(table, "Display name suffix", suffix);
            olderFirmwarePatch.Text = "Replace legacy ARM64 Oculus loader with pinned Event Horizon loader (default off)"; AddRow(table, "Older firmware", olderFirmwarePatch);
            automaticPreflight.Text = "Check APK archive, manifest, and package IDs before building (default on)"; AddRow(table, "Preflight", automaticPreflight);
            copyObbs.Text = "Detect, rename and copy associated OBB files (default on)"; AddRow(table, "OBB handling", copyObbs);
            verify.Text = "Verify signed APK before publishing (default on)"; AddRow(table, "Verification", verify);
            displayName.Text = "Change launcher display label"; AddRow(table, "Application label", displayName);
            javaRename.Text = "Also rename Java class packages (unsafe; blocked when JNI libraries exist)"; AddRow(table, "Java namespace", javaRename);
            replaceSource.Text = "Replace source folder after verified build (requires confirmation)"; AddRow(table, "Source replacement", replaceSource);
            deleteAfterInstall.Text = "Delete built output after verified installation"; AddRow(table, "Post-install cleanup", deleteAfterInstall);
            keyBackupReminder.Text = "Remind me once to export a signing identity after the first successful build (default on)"; AddRow(table, "Signing key backup", keyBackupReminder);
            var controls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            var save = Button("Save settings", 130); save.Click += (s, e) => SaveOptions(); controls.Controls.Add(save);
            var repair = Button("Repair / download tools", 190); repair.Click += async (s, e) => await RepairTools(); controls.Controls.Add(repair);
            var replay = Button("Replay quick start", 150); replay.Click += (s, e) => ShowQuickStart(); controls.Controls.Add(replay);
            AddRow(table, "Tools", controls);
            AddRow(table, "Security", new Label { AutoSize = true, MaximumSize = new Size(720, 0), Text = "Use only APKs you own or are authorized to modify. This tool does not bypass entitlements, DRM, licensing, or platform security. Build staging and saved identities remain under your Windows profile." });
        }

        private Control PathField(TextBox box)
        {
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 }; panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90)); box.Dock = DockStyle.Fill; panel.Controls.Add(box, 0, 0);
            var browse = Button("Browse", 80); browse.Dock = DockStyle.Fill; browse.Click += (s, e) => { using (var d = new OpenFileDialog { Filter = "Executables and JAR files|*.exe;*.jar|All files|*.*" }) if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.FileName; }; panel.Controls.Add(browse, 1, 0); return panel;
        }

        private Control RowButtons(params (string, Action)[] buttons)
        {
            var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            foreach (var item in buttons) { var b = Button(item.Item1); b.Click += (s, e) => item.Item2(); panel.Controls.Add(b); }
            return panel;
        }

        private static void AddRow(TableLayoutPanel table, string caption, Control control, Control extra = null)
        {
            int row = table.RowCount++; table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var label = new Label { Text = caption, AutoSize = true, ForeColor = Color.Gainsboro, Anchor = AnchorStyles.Left, Padding = new Padding(0, 7, 5, 5) };
            table.Controls.Add(label, 0, row); table.Controls.Add(control, 1, row); if (extra != null) { table.Controls.Add(extra, 2, row); table.ColumnCount = 3; table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); }
            control.Margin = new Padding(4, 4, 8, 8); if (control.Height < 27 && control is TextBox) control.Height = 27;
        }

        private void LoadOptions()
        {
            var o = QuestRenamerSettings.Current; tag.Text = o.DefaultTag; outputFolder.Text = o.OutputDirectory; javaPath.Text = o.JavaPath; apktoolPath.Text = o.ApktoolPath; signerPath.Text = o.SignerPath; keytoolPath.Text = o.KeytoolPath; suffix.Text = o.LabelSuffix;
            copyObbs.Checked = o.CopyObbs; verify.Checked = o.VerifyBuild; displayName.Checked = o.ChangeDisplayName; javaRename.Checked = o.RenameJavaPackages; replaceSource.Checked = o.ReplaceSource; deleteAfterInstall.Checked = o.DeleteSourceAfterInstall;
            olderFirmwarePatch.Checked = o.OlderFirmwarePatch; automaticPreflight.Checked = o.AutomaticPreflight; keyBackupReminder.Checked = o.KeyBackupReminder;
        }

        private void SaveOptions()
        {
            if (!RegexTagValid(tag.Text)) { MessageBox.Show(this, "The suggested package tag must start with a letter and use 1–16 letters, numbers, or underscores."); return; }
            var o = QuestRenamerSettings.Current; o.DefaultTag = tag.Text.Trim(); o.OutputDirectory = outputFolder.Text.Trim(); o.JavaPath = javaPath.Text.Trim(); o.ApktoolPath = apktoolPath.Text.Trim(); o.SignerPath = signerPath.Text.Trim(); o.KeytoolPath = keytoolPath.Text.Trim(); o.LabelSuffix = suffix.Text; o.CopyObbs = copyObbs.Checked; o.VerifyBuild = verify.Checked; o.ChangeDisplayName = displayName.Checked; o.RenameJavaPackages = javaRename.Checked; o.ReplaceSource = replaceSource.Checked; o.DeleteSourceAfterInstall = deleteAfterInstall.Checked; o.OlderFirmwarePatch = olderFirmwarePatch.Checked; o.AutomaticPreflight = automaticPreflight.Checked; o.KeyBackupReminder = keyBackupReminder.Checked; QuestRenamerSettings.Save(); AppendLog("Quest APK Renamer settings saved.");
        }

        private void ShowQuickStart()
        {
            MessageBox.Show(this, "1. Choose an APK or game folder and inspect it.\r\n\r\n2. Review the original and suggested package IDs, then build a separate signed copy. Source files are preserved by default.\r\n\r\n3. Connect a Quest in Rookie, install the build, and retry OBB/game-data transfers if needed.\r\n\r\nSigning identities are required for future updates. Export and securely back them up from Signing identities.", "Quest APK Renamer quick start", MessageBoxButtons.OK, MessageBoxIcon.Information);
            QuestRenamerSettings.Current.TutorialSeen = true; QuestRenamerSettings.Save();
        }

        private static bool RegexTagValid(string value) => System.Text.RegularExpressions.Regex.IsMatch((value ?? "").Trim(), "^[a-zA-Z][a-zA-Z0-9_]{0,15}$");
        private void BrowseSource(bool folder)
        {
            if (folder) { using (var d = new FolderBrowserDialog { SelectedPath = Directory.Exists(source.Text) ? source.Text : Environment.CurrentDirectory }) if (d.ShowDialog(this) == DialogResult.OK) source.Text = d.SelectedPath; }
            else { using (var d = new OpenFileDialog { Filter = "Android APK (*.apk)|*.apk|All files (*.*)|*.*", InitialDirectory = File.Exists(source.Text) ? Path.GetDirectoryName(source.Text) : Environment.CurrentDirectory }) if (d.ShowDialog(this) == DialogResult.OK) source.Text = d.FileName; }
            QuestRenamerSettings.Current.LastSourceFolder = source.Text; QuestRenamerSettings.Save();
        }
        private void BrowseOutput() { using (var d = new FolderBrowserDialog { SelectedPath = Directory.Exists(output.Text) ? output.Text : QuestRenamerSettings.Current.OutputDirectory }) if (d.ShowDialog(this) == DialogResult.OK) output.Text = Path.Combine(d.SelectedPath, "Renamed"); }
        private void Suggest()
        {
            try { if (inspected == null) { MessageBox.Show(this, "Inspect the APK first so its original package ID can be read."); return; } target.Text = QuestApkRenamer.SuggestPackageId(inspected.PackageId, QuestRenamerSettings.Current.DefaultTag); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Package ID", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private async Task InspectCurrent()
        {
            if (operationBusy) return;
            if (string.IsNullOrWhiteSpace(source.Text)) { MessageBox.Show(this, "Select an APK or game folder first."); return; }
            using (var cts = new CancellationTokenSource())
            {
                cancellation = cts; SetBusy(true, "Inspecting APK");
                try
                {
                    inspected = await Task.Run(() => QuestApkRenamer.InspectAsync(source.Text, AppendLog, cts.Token));
                    if (string.IsNullOrWhiteSpace(target.Text)) target.Text = QuestApkRenamer.SuggestPackageId(inspected.PackageId, QuestRenamerSettings.Current.DefaultTag);
                    status.Text = "Inspected " + inspected.PackageId; AppendLog("Package ID: " + inspected.PackageId + "; label: " + inspected.Label + "; version: " + inspected.Version);
                    var box = tabs.TabPages[1].Controls.Find("inspectorDetails", true).FirstOrDefault() as RichTextBox; if (box != null) AppendInspectorPreview(box);
                }
                catch (Exception ex) { AppendLog("Inspection failed: " + ex.Message); ShowError("Inspection failed", ex); }
                finally { SetBusy(false, "Ready"); }
            }
        }

        private void AppendInspectorPreview(RichTextBox box)
        {
            if (inspected == null) return;
            string proposed = target.Text.Trim();
            box.Clear(); box.AppendText("APK: " + inspected.ApkPath + "\r\nOriginal package: " + inspected.PackageId + "\r\nProposed package: " + proposed + "\r\nLabel: " + inspected.Label + "\r\nVersion: " + inspected.Version + "\r\n" + inspected.Signing + "\r\n");
            if (!QuestApkRenamer.ValidPackageId(proposed)) box.AppendText("WARNING: Proposed package ID is invalid.\r\n");
            foreach (string warning in inspected.Warnings) box.AppendText("WARNING: " + warning + "\r\n");
            box.AppendText("Manifest preview: package=\"" + inspected.PackageId + "\" → package=\"" + proposed + "\"\r\nJava class and JNI namespace references remain unchanged. Provider authorities and app identity references are rewritten.\r\nNative ABIs: " + (inspected.NativeAbis.Count == 0 ? "none" : string.Join(", ", inspected.NativeAbis)) + "\r\nPermissions (" + inspected.Permissions.Count + "): " + string.Join(", ", inspected.Permissions) + "\r\nComponents (" + inspected.Components.Count + "): " + string.Join(", ", inspected.Components) + "\r\nAssociated OBB files: " + inspected.Obbs.Count);
        }

        private async Task<RenamerResult> BuildSource(string path, string targetPackage, string outputRoot)
        {
            cancellation = new CancellationTokenSource(); SetBusy(true, "Building renamed APK");
            try
            {
                return await Task.Run(() => QuestApkRenamer.BuildAsync(path, targetPackage, outputRoot, appName.Text.Trim(), AppendLog, value => ReportProgress(value, "Building renamed APK"), cancellation.Token));
            }
            finally { SetBusy(false, "Ready"); }
        }

        private async Task BuildOne()
        {
            if (operationBusy) return;
            try
            {
                if (inspected == null) await InspectCurrent();
                if (inspected == null) return;
                if (!QuestApkRenamer.ValidPackageId(target.Text)) throw new InvalidDataException("Enter a valid target package ID.");
                string destination = string.IsNullOrWhiteSpace(output.Text) ? Path.Combine(QuestRenamerSettings.Current.OutputDirectory, target.Text.Trim()) : output.Text.Trim();
                RenamerResult result;
                if (QuestRenamerSettings.Current.ReplaceSource)
                {
                    if (MessageBox.Show(this, "Replace the selected source game folder after a successful verified build? The original will first be moved to a sibling recovery folder.", "Confirm source replacement", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    string sourceRoot = Directory.Exists(source.Text) ? Path.GetFullPath(source.Text) : Path.GetDirectoryName(Path.GetFullPath(source.Text));
                    if (string.IsNullOrWhiteSpace(sourceRoot) || sourceRoot.TrimEnd(Path.DirectorySeparatorChar) == Path.GetPathRoot(sourceRoot).TrimEnd(Path.DirectorySeparatorChar) || sourceRoot.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The selected source folder is too broad to replace safely.");
                    string stagedFolder = sourceRoot + ".renamed-staging-" + Guid.NewGuid().ToString("N");
                    result = await BuildSource(source.Text, target.Text.Trim(), stagedFolder);
                    string backup = sourceRoot + " - Original Backup " + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    try
                    {
                        Directory.Move(sourceRoot, backup);
                        try { Directory.Move(stagedFolder, sourceRoot); }
                        catch { if (!Directory.Exists(sourceRoot) && Directory.Exists(backup)) Directory.Move(backup, sourceRoot); throw; }
                    }
                    catch { try { if (Directory.Exists(stagedFolder)) Directory.Delete(stagedFolder, true); } catch { } throw; }
                    result.OutputFolder = sourceRoot; result.ApkPath = Path.Combine(sourceRoot, Path.GetFileName(result.ApkPath));
                    result.Obbs = result.Obbs.Select(p => Path.Combine(sourceRoot, "obb", target.Text.Trim(), Path.GetFileName(p))).ToList();
                    result.ExtraFiles = result.ExtraFiles.Select(p => Path.Combine(sourceRoot, target.Text.Trim(), p.Substring(Path.Combine(stagedFolder, target.Text.Trim()).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))).ToList();
                    AppendLog("Verified source replacement. Original source retained at: " + backup);
                }
                else result = await BuildSource(source.Text, target.Text.Trim(), destination);
                built[result.PackageId] = result; output.Text = result.OutputFolder; AppendLog("Build verified and saved: " + result.ApkPath); status.Text = "Build complete";
                if (QuestRenamerSettings.Current.KeyBackupReminder && !QuestRenamerSettings.Current.BackupReminderShown)
                {
                    QuestRenamerSettings.Current.BackupReminderShown = true; QuestRenamerSettings.Save();
                    if (MessageBox.Show(this, "This package's signing identity is required for future updates. Export a backup now and store it somewhere secure?", "Back up signing identity", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    {
                        using (var dialog = new SaveFileDialog { Filter = "Quest app identity (*.qarlib)|*.qarlib", FileName = result.PackageId + ".qarlib" })
                            if (dialog.ShowDialog(this) == DialogResult.OK) QuestApkRenamer.ExportIdentity(result.PackageId, dialog.FileName);
                    }
                }
            }
            catch (Exception ex) { AppendLog("Build failed: " + ex.Message); ShowError("Build failed", ex); }
        }

        private async Task InstallCurrent()
        {
            if (operationBusy) return;
            try
            {
                if (!built.TryGetValue(target.Text.Trim(), out var result))
                {
                    if (MessageBox.Show(this, "No verified build is loaded. Build the renamed APK now?", "Build before install", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                    await BuildOne(); if (!built.TryGetValue(target.Text.Trim(), out result)) return;
                }
                cancellation = new CancellationTokenSource(); SetBusy(true, "Installing to Quest");
                await QuestApkRenamer.InstallAsync(result, AppendLog, cancellation.Token, ReportProgress); status.Text = "Installed and verified";
            }
            catch (Exception ex) { AppendLog("Install failed: " + ex.Message); ShowError("Install failed", ex); }
            finally { SetBusy(false, "Ready"); }
        }

        private async Task RetryDataTransfers()
        {
            if (operationBusy) return;
            if (!built.TryGetValue(target.Text.Trim(), out var result)) { MessageBox.Show(this, "Build the renamed application first. Retry copies only its associated OBB and game data."); return; }
            cancellation = new CancellationTokenSource(); SetBusy(true, "Retrying OBB and game data transfers");
            try { await QuestApkRenamer.RetryDataTransfersAsync(result, AppendLog, cancellation.Token, ReportProgress); status.Text = "Game data verified"; }
            catch (Exception ex) { AppendLog("Data transfer retry failed: " + ex.Message); ShowError("Data transfer retry failed", ex); }
            finally { SetBusy(false, "Ready"); }
        }

        private void AddQueueFiles()
        {
            using (var d = new OpenFileDialog { Filter = "Android APK (*.apk)|*.apk", Multiselect = true }) if (d.ShowDialog(this) == DialogResult.OK) foreach (string path in d.FileNames) if (!QueueContains(path)) queue.Items.Add(path + " | Queued");
        }
        private void AddQueueFolders()
        {
            using (var d = new FolderBrowserDialog()) if (d.ShowDialog(this) == DialogResult.OK) if (!QueueContains(d.SelectedPath)) queue.Items.Add(d.SelectedPath + " | Queued");
        }
        private bool QueueContains(string path) => queue.Items.Cast<object>().Any(item => item.ToString().StartsWith(path + " | ", StringComparison.OrdinalIgnoreCase));
        private async Task ProcessQueue(bool onlyFailed = false)
        {
            if (operationBusy) return;
            if (queue.Items.Count == 0) return;
            cancellation = new CancellationTokenSource(); SetBusy(true, "Processing bulk queue"); int done = 0; int total = queue.Items.Count;
            try
            {
                for (int i = 0; i < queue.Items.Count; i++)
                {
                    string row = queue.Items[i].ToString(); if (onlyFailed && !row.EndsWith("| Failed", StringComparison.Ordinal)) continue;
                    cancellation.Token.ThrowIfCancellationRequested(); string path = row.Substring(0, row.LastIndexOf(" | ", StringComparison.Ordinal));
                    UpdateQueueStatus(i, path + " | Inspecting");
                    try
                    {
                        var inspection = await Task.Run(() => QuestApkRenamer.InspectAsync(path, AppendLog, cancellation.Token)); string packageId = QuestApkRenamer.SuggestPackageId(inspection.PackageId, QuestRenamerSettings.Current.DefaultTag);
                        string dest = Path.Combine(QuestRenamerSettings.Current.OutputDirectory, packageId);
                        UpdateQueueStatus(i, path + " | Building");
                        var result = await Task.Run(() => QuestApkRenamer.BuildAsync(path, packageId, dest, AppendLog, p => UpdateQueueStatus(i, path + " | Building " + p + "%"), cancellation.Token)); built[packageId] = result; UpdateQueueStatus(i, path + " | Success: " + packageId);
                    }
                    catch (OperationCanceledException) { UpdateQueueStatus(i, path + " | Cancelled"); throw; }
                    catch (Exception ex) { UpdateQueueStatus(i, path + " | Failed"); AppendLog(path + " failed: " + ex.Message); }
                    done++; var bar = tabs.TabPages[2].Controls.Find("bulkProgress", true).FirstOrDefault() as ProgressBar; if (bar != null) bar.Value = total == 0 ? 0 : done * 100 / total;
                }
            }
            catch (OperationCanceledException) { AppendLog("Bulk processing cancelled at an item boundary."); }
            finally { SetBusy(false, "Ready"); }
        }
        private Task RetryQueue() => ProcessQueue(true);
        private void UpdateQueueStatus(int index, string value)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<int, string>(UpdateQueueStatus), index, value); } catch { } return; }
            if (index >= 0 && index < queue.Items.Count) queue.Items[index] = value;
        }

        private async Task RefreshLibrary()
        {
            if (operationBusy) return;
            SetBusy(true, "Refreshing connected Quest library");
            library.Items.Clear();
            try
            {
                string output = await Task.Run(() => ADB.RunAdbCommandToString("shell pm list packages -3", true).Output);
                var remoteIdentities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string remoteList = await Task.Run(() => ADB.RunAdbCommandToString("shell ls -1 /sdcard/QAPKR/identities", true).Output);
                foreach (string line in remoteList.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) if (QuestApkRenamer.ValidPackageId(line.Trim())) remoteIdentities.Add(line.Trim());
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string id = line.Trim().StartsWith("package:") ? line.Trim().Substring(8) : ""; if (!QuestApkRenamer.ValidPackageId(id)) continue;
                    string identity = Path.Combine(QuestRenamerSettings.DataRoot, "identities", id);
                    bool localKey = File.Exists(Path.Combine(identity, "identity.p12")); bool headsetKey = remoteIdentities.Contains(id);
                    library.Items.Add(id + (localKey ? (headsetKey ? "  | identity on this Quest" : "  | local identity") : (headsetKey ? "  | identity on this Quest" : "")));
                }
                if (library.Items.Count == 0) library.Items.Add("No installed user packages found. Connect a Quest in Rookie first.");
            }
            catch (Exception ex) { ShowError("Could not refresh Quest library", ex); }
            finally { SetBusy(false, "Ready"); }
        }

        private async Task InstallSelectedQueueItem()
        {
            if (operationBusy) return;
            if (queue.SelectedItem == null) { MessageBox.Show(this, "Select a successfully built queue item first."); return; }
            string row = queue.SelectedItem.ToString(); int marker = row.LastIndexOf("Success: ", StringComparison.Ordinal);
            if (marker < 0) { MessageBox.Show(this, "The selected item has no successful build to install."); return; }
            string id = row.Substring(marker + "Success: ".Length).Trim();
            if (!built.TryGetValue(id, out var item)) { MessageBox.Show(this, "The built output is no longer available. Reprocess the item."); return; }
            cancellation = new CancellationTokenSource(); SetBusy(true, "Installing bulk queue item");
            try { await QuestApkRenamer.InstallAsync(item, AppendLog, cancellation.Token, ReportProgress); AppendLog("Installed queue item: " + id); }
            catch (Exception ex) { AppendLog("Install failed for " + id + ": " + ex.Message); ShowError("Bulk install failed", ex); }
            finally { SetBusy(false, "Ready"); }
        }

        private void ExportIdentity()
        {
            string id = GetSelectedIdentityId(); if (id == null) return;
            using (var d = new SaveFileDialog { Filter = "Quest app identity (*.qarlib)|*.qarlib", FileName = id + ".qarlib" }) if (d.ShowDialog(this) == DialogResult.OK) try { QuestApkRenamer.ExportIdentity(id, d.FileName); AppendLog("Identity exported. Store this archive privately."); } catch (Exception ex) { ShowError("Export failed", ex); }
        }
        private void ImportIdentity()
        {
            string id = GetSelectedIdentityId(); if (id == null) return;
            using (var d = new OpenFileDialog { Filter = "Quest app identity (*.qarlib)|*.qarlib" }) if (d.ShowDialog(this) == DialogResult.OK) try { bool replace = Directory.Exists(Path.Combine(QuestRenamerSettings.DataRoot, "identities", id)); if (replace && MessageBox.Show(this, "Replace the existing signing identity for " + id + "?", "Confirm identity replacement", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return; QuestApkRenamer.ImportIdentity(id, d.FileName, replace); AppendLog("Identity restored for " + id); } catch (Exception ex) { ShowError("Import failed", ex); }
        }
        private void RemoveIdentity()
        {
            string id = GetSelectedIdentityId(); if (id == null) return;
            if (MessageBox.Show(this, "Permanently remove the signing key for " + id + "? Existing apps signed with it will no longer accept updates signed by this key.", "Confirm identity removal", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes) try { QuestApkRenamer.RemoveIdentity(id); AppendLog("Identity removed for " + id); } catch (Exception ex) { ShowError("Remove failed", ex); }
        }
        private string GetSelectedIdentityId()
        {
            string selected = library.SelectedItem == null ? target.Text.Trim() : library.SelectedItem.ToString().Split(' ')[0];
            if (!QuestApkRenamer.ValidPackageId(selected)) { MessageBox.Show(this, "Select an installed app or enter a valid target package ID."); return null; } return selected;
        }

        private async Task RepairTools()
        {
            if (operationBusy) return;
            cancellation = new CancellationTokenSource(); SetBusy(true, "Downloading and verifying tools");
            try { await Task.Run(() => QuestApkRenamer.RepairToolsAsync(AppendLog, cancellation.Token)); LoadOptions(); AppendLog("APK tools are ready."); }
            catch (Exception ex) { ShowError("Tool setup failed", ex); }
            finally { SetBusy(false, "Ready"); }
        }

        private void SetBusy(bool busy, string message) { operationBusy = busy; status.Text = message; UseWaitCursor = busy; tabs.Enabled = !busy; cancelAll.Enabled = busy; }
        private void ReportProgress(int value, string message)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<int, string>(ReportProgress), value, message); } catch { } return; }
            progress.Value = Math.Max(progress.Minimum, Math.Min(progress.Maximum, value)); status.Text = message;
        }
        private void AppendLog(string message)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<string>(AppendLog), message); } catch { } return; }
            Logger.Log("Quest APK Renamer: " + message, message.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 ? LogLevel.ERROR : LogLevel.INFO);
            log.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine); log.SelectionStart = log.TextLength; log.ScrollToCaret();
        }
        private void ShowError(string title, Exception ex) { if (IsDisposed) return; if (InvokeRequired) { BeginInvoke(new Action(() => ShowError(title, ex))); return; } MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
