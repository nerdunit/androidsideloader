using AndroidSideloader.Properties;
using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AndroidSideloader
{
    public partial class SettingsForm : Form
    {
        private static readonly SettingsManager _settings = SettingsManager.Instance;
        private readonly ToggleSwitch _questApkRenamerToggle;
        private readonly Panel _questApkRenamerOptions;
        private readonly Dictionary<Control, int> _questShiftTargets = new Dictionary<Control, int>();
        private readonly Dictionary<string, Control> _questOptionControls = new Dictionary<string, Control>();
        private const int QuestOptionsHeight = 490;
        private readonly int _questApkRenamerOptionsTop;
        private bool _loadingQuestOptions;

        public SettingsForm()
        {
            InitializeComponent();

            _questApkRenamerToggle = new ToggleSwitch
            {
                Name = "questApkRenamerEnabled",
                Checked = false,
                Location = new System.Drawing.Point(28, 98),
                Size = new System.Drawing.Size(36, 18),
                OnColor = System.Drawing.Color.FromArgb(93, 203, 173),
                OffColor = System.Drawing.Color.FromArgb(60, 65, 75),
                ThumbColor = System.Drawing.Color.White
            };
            var renamerLabel = new Label
            {
                Name = "questApkRenamerLabel",
                Text = "Quest APK Renamer",
                AutoSize = true,
                ForeColor = System.Drawing.Color.White,
                BackColor = System.Drawing.Color.Transparent,
                Location = new System.Drawing.Point(70, 99),
                Font = new System.Drawing.Font("Segoe UI", 9F),
                Cursor = Cursors.Hand
            };
            renamerLabel.Click += (sender, args) => _questApkRenamerToggle.Checked = !_questApkRenamerToggle.Checked;
            Controls.Add(renamerLabel);
            Controls.Add(_questApkRenamerToggle);

            _questApkRenamerOptions = new Panel
            {
                Name = "questApkRenamerOptions",
                Location = new System.Drawing.Point(20, 122),
                Size = new System.Drawing.Size(510, QuestOptionsHeight),
                AutoScroll = true,
                BackColor = System.Drawing.Color.FromArgb(20, 24, 29),
                Visible = false
            };
            _questApkRenamerOptionsTop = _questApkRenamerOptions.Top;
            BuildQuestApkRenamerOptions();
            LoadQuestApkRenamerOptions();
            Controls.Add(_questApkRenamerOptions);
            Controls.SetChildIndex(_questApkRenamerOptions, 0);

            int firstFollowingSectionTop = lblDownloadSection.Top;
            int sectionGap = separator1.Top - toggleMessageBoxes.Bottom;
            int sectionOffset = _questApkRenamerToggle.Bottom + sectionGap - separator1.Top;
            separator1.Top += sectionOffset;
            foreach (Control control in Controls)
                if (control != _questApkRenamerToggle && control != renamerLabel && control != _questApkRenamerOptions && control != separator1 && control.Top >= firstFollowingSectionTop)
                    control.Top += sectionOffset;

            foreach (Control control in Controls)
                if (control != _questApkRenamerToggle && control != renamerLabel && control != _questApkRenamerOptions && (control == separator1 || control.Top >= lblDownloadSection.Top))
                    _questShiftTargets[control] = control.Top;
            AutoScroll = true;

            _questApkRenamerToggle.SetCheckedSilent(QuestRenamerSettings.Current.Enabled);
            SetQuestApkRenamerExpanded(_questApkRenamerToggle.Checked);
            _questApkRenamerToggle.CheckedChanged += QuestApkRenamerToggle_CheckedChanged;

            // Use same icon as the executable
            this.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }

        private void SettingsForm_Load(object sender, EventArgs e)
        {
            CenterToParent();
            initSettings();
            initToolTips();
        }

        private void initSettings()
        {
            // Use SetCheckedSilent to avoid triggering events during initialization
            toggleCheckForUpdates.SetCheckedSilent(_settings.CheckForUpdates);
            toggleMessageBoxes.SetCheckedSilent(_settings.EnableMessageBoxes);
            toggleDeleteAfterInstall.SetCheckedSilent(_settings.DeleteAllAfterInstall);
            toggleUserJson.SetCheckedSilent(_settings.UserJsonOnGameInstall);
            toggleNoDeviceMode.SetCheckedSilent(_settings.NodeviceMode);
            toggleBMBF.SetCheckedSilent(_settings.BMBFChecked);
            toggleAutoReinstall.SetCheckedSilent(_settings.AutoReinstall);
            toggleSingleThread.SetCheckedSilent(_settings.SingleThreadMode);
            toggleVirtualFilesystem.SetCheckedSilent(_settings.VirtualFilesystemCompatibility);
            toggleUseDownloadedFiles.SetCheckedSilent(_settings.UseDownloadedFiles);
            toggleTrailers.SetCheckedSilent(_settings.TrailersEnabled);
            toggleShowAdultContent.SetCheckedSilent(_settings.ShowAdultContent);
            bandwidthLimitTextBox.Text = _settings.BandwidthLimit.ToString();

            // Handle no device mode disabling delete after install
            if (toggleNoDeviceMode.Checked)
            {
                toggleDeleteAfterInstall.SetCheckedSilent(false);
                toggleDeleteAfterInstall.Enabled = false;
                lblDeleteAfterInstall.ForeColor = System.Drawing.Color.FromArgb(100, 100, 100);
            }

            toggleProxy.Checked = _settings.useProxy;
            proxyAddressTextBox.Text = _settings.ProxyAddress;
            proxyPortTextBox.Text = _settings.ProxyPort;
        }

        private void initToolTips()
        {
            ToolTip toolTip = new ToolTip();
            toolTip.SetToolTip(_questApkRenamerToggle, "Enable Quest APK Renamer and expand its settings");
            toolTip.SetToolTip(Controls.Find("questApkRenamerLabel", false).FirstOrDefault(), "Enable Quest APK Renamer and expand its settings");
            toolTip.SetToolTip(toggleCheckForUpdates, "Check for available application updates on startup");
            toolTip.SetToolTip(lblCheckForUpdates, "Check for available application updates on startup");
            toolTip.SetToolTip(toggleMessageBoxes, "Show message boxes after every completed task");
            toolTip.SetToolTip(lblMessageBoxes, "Show message boxes after every completed task");
            toolTip.SetToolTip(toggleDeleteAfterInstall, "Delete game files after downloading and installing");
            toolTip.SetToolTip(lblDeleteAfterInstall, "Delete game files after downloading and installing");
            toolTip.SetToolTip(toggleUseDownloadedFiles, "Always install downloaded files without prompting to re-download");
            toolTip.SetToolTip(lblUseDownloadedFiles, "Always install downloaded files without prompting to re-download");
            toolTip.SetToolTip(toggleTrailers, "Show game trailers when selecting a game");
            toolTip.SetToolTip(lblTrailers, "Show game trailers when selecting a game");
        }

        private void SaveAllSettings()
        {
            string input = bandwidthLimitTextBox.Text;
            Regex regex = new Regex(@"^\d+(\.\d+)?$");

            if (regex.IsMatch(input) && float.TryParse(input, out float bandwidthLimit))
            {
                _settings.BandwidthLimit = bandwidthLimit;
            }

            _settings.CheckForUpdates = toggleCheckForUpdates.Checked;
            _settings.EnableMessageBoxes = toggleMessageBoxes.Checked;
            _settings.DeleteAllAfterInstall = toggleDeleteAfterInstall.Checked;
            _settings.UserJsonOnGameInstall = toggleUserJson.Checked;
            _settings.NodeviceMode = toggleNoDeviceMode.Checked;
            _settings.BMBFChecked = toggleBMBF.Checked;
            _settings.AutoReinstall = toggleAutoReinstall.Checked;
            _settings.SingleThreadMode = toggleSingleThread.Checked;
            _settings.VirtualFilesystemCompatibility = toggleVirtualFilesystem.Checked;
            _settings.UseDownloadedFiles = toggleUseDownloadedFiles.Checked;
            _settings.TrailersEnabled = toggleTrailers.Checked;
            _settings.ShowAdultContent = toggleShowAdultContent.Checked;
            _settings.useProxy = toggleProxy.Checked;

            SaveQuestApkRenamerOptions();

            if (Program.form != null)
            {
                Program.form.SetTrailerVisibility(toggleTrailers.Checked);
                Program.form.UpdateSideloadingUI();
                Program.form.RefreshAdultContentFilter();
            }

            _settings.Save();
        }

        private void QuestApkRenamerToggle_CheckedChanged(object sender, EventArgs e)
        {
            QuestRenamerSettings.Current.Enabled = _questApkRenamerToggle.Checked;
            QuestRenamerSettings.Save();
            SetQuestApkRenamerExpanded(_questApkRenamerToggle.Checked);
            Program.form?.UpdateQuestRenamerAvailability();
        }

        private void SetQuestApkRenamerExpanded(bool expanded)
        {
            _questApkRenamerOptions.Visible = expanded;
            int expansionOffset = expanded ? _questApkRenamerOptions.Height + 8 : 0;
            int scrollOffset = -AutoScrollPosition.Y;
            foreach (var target in _questShiftTargets)
                target.Key.Top = target.Value + expansionOffset - scrollOffset;
            int contentBottom = _questShiftTargets.Max(target => target.Value + target.Key.Height + expansionOffset);
            if (expanded) contentBottom = Math.Max(contentBottom, _questApkRenamerOptionsTop + _questApkRenamerOptions.Height + 8);
            AutoScrollMinSize = new System.Drawing.Size(0, Math.Max(ClientSize.Height, contentBottom));
            if (expanded) LoadQuestApkRenamerOptions();
            PerformLayout();
        }

        private void BuildQuestApkRenamerOptions()
        {
            int y = 8;
            AddQuestOptionHeading("APK processing", ref y);
            AddQuestOptionToggle("AutoRenameBeforeInstall", "Automatically rename package IDs before Rookie installs", QuestRenamerSettings.Current.AutoRenameBeforeInstall, ref y);
            AddQuestOptionToggle("CopyObbs", "Copy associated OBB and game data", QuestRenamerSettings.Current.CopyObbs, ref y);
            AddQuestOptionToggle("VerifyBuild", "Verify APK signature after build", QuestRenamerSettings.Current.VerifyBuild, ref y);
            AddQuestOptionToggle("OlderFirmwarePatch", "Apply verified older-firmware loader patch", QuestRenamerSettings.Current.OlderFirmwarePatch, ref y);
            AddQuestOptionToggle("AutomaticPreflight", "Check APK, manifest, and package IDs before build", QuestRenamerSettings.Current.AutomaticPreflight, ref y);
            AddQuestOptionToggle("ChangeDisplayName", "Customize the app display name", QuestRenamerSettings.Current.ChangeDisplayName, ref y);
            AddQuestOptionToggle("RenameJavaPackages", "Rename Java packages (unsafe; blocked with JNI libraries)", QuestRenamerSettings.Current.RenameJavaPackages, ref y);
            AddQuestOptionToggle("ReplaceSource", "Replace source folder after verified build", QuestRenamerSettings.Current.ReplaceSource, ref y);
            AddQuestOptionToggle("DeleteSourceAfterInstall", "Delete built output after verified install", QuestRenamerSettings.Current.DeleteSourceAfterInstall, ref y);
            AddQuestOptionToggle("KeyBackupReminder", "Show one-time signing-key backup reminder", QuestRenamerSettings.Current.KeyBackupReminder, ref y);
            y += 4;
            AddQuestOptionHeading("Defaults and tool paths", ref y);
            AddQuestOptionText("Default package tag", "DefaultTag", ref y);
            AddQuestOptionText("Output directory", "OutputDirectory", ref y);
            AddQuestOptionText("Display name suffix", "LabelSuffix", ref y);
            AddQuestOptionText("Java executable", "JavaPath", ref y);
            AddQuestOptionText("Apktool JAR", "ApktoolPath", ref y);
            AddQuestOptionText("APK signer JAR", "SignerPath", ref y);
            AddQuestOptionText("Keytool executable", "KeytoolPath", ref y);
            var replay = new Button { Name = "questReplayTutorial", Text = "Replay quick start", Location = new System.Drawing.Point(194, y + 4), Size = new System.Drawing.Size(130, 26), FlatStyle = FlatStyle.Flat, BackColor = System.Drawing.Color.FromArgb(50, 55, 65), ForeColor = System.Drawing.Color.White, Font = new System.Drawing.Font("Segoe UI", 9F), Cursor = Cursors.Hand };
            replay.Click += (sender, args) => { if (_questApkRenamerToggle.Checked) ShowQuestQuickStart(); };
            _questApkRenamerOptions.Controls.Add(replay);
        }

        private void AddQuestOptionHeading(string text, ref int y)
        {
            var heading = new Label { Text = text, AutoSize = true, Location = new System.Drawing.Point(12, y), ForeColor = System.Drawing.Color.FromArgb(93, 203, 173), Font = new System.Drawing.Font("Segoe UI", 9F, System.Drawing.FontStyle.Bold) };
            _questApkRenamerOptions.Controls.Add(heading); y += 24;
        }

        private void AddQuestOptionToggle(string name, string text, bool initialValue, ref int y)
        {
            var toggle = new ToggleSwitch { Name = "questOption_" + name, Location = new System.Drawing.Point(18, y), Size = new System.Drawing.Size(36, 18), OnColor = System.Drawing.Color.FromArgb(93, 203, 173), OffColor = System.Drawing.Color.FromArgb(60, 65, 75), ThumbColor = System.Drawing.Color.White };
            toggle.SetCheckedSilent(initialValue);
            var label = new Label { Text = text, AutoSize = true, MaximumSize = new System.Drawing.Size(440, 0), Location = new System.Drawing.Point(64, y + 1), ForeColor = System.Drawing.Color.White, Font = new System.Drawing.Font("Segoe UI", 9F), Cursor = Cursors.Hand };
            label.Click += (sender, args) => toggle.Checked = !toggle.Checked;
            toggle.CheckedChanged += (sender, args) => SaveQuestApkRenamerOptions();
            _questApkRenamerOptions.Controls.Add(toggle); _questApkRenamerOptions.Controls.Add(label); _questOptionControls[name] = toggle; y += 25;
        }

        private void AddQuestOptionText(string labelText, string name, ref int y)
        {
            var label = new Label { Text = labelText, AutoSize = false, Size = new System.Drawing.Size(174, 22), Location = new System.Drawing.Point(12, y + 2), ForeColor = System.Drawing.Color.White, Font = new System.Drawing.Font("Segoe UI", 9F), TextAlign = System.Drawing.ContentAlignment.MiddleLeft };
            var field = new TextBox { Name = "questOption_" + name, Location = new System.Drawing.Point(194, y), Size = new System.Drawing.Size(292, 23), BackColor = System.Drawing.Color.FromArgb(40, 44, 52), BorderStyle = BorderStyle.FixedSingle, ForeColor = System.Drawing.Color.White, Font = new System.Drawing.Font("Segoe UI", 9F) };
            field.Validated += (sender, args) => SaveQuestApkRenamerOptions();
            _questApkRenamerOptions.Controls.Add(label); _questApkRenamerOptions.Controls.Add(field); _questOptionControls[name] = field; y += 27;
        }

        private void LoadQuestApkRenamerOptions()
        {
            _loadingQuestOptions = true;
            var options = QuestRenamerSettings.Current;
            foreach (var item in _questOptionControls)
            {
                var toggle = item.Value as ToggleSwitch;
                if (toggle != null)
                {
                    var property = typeof(QuestRenamerOptions).GetProperty(item.Key);
                    if (property != null) toggle.SetCheckedSilent((bool)property.GetValue(options));
                }
                else if (item.Value is TextBox field)
                {
                    var property = typeof(QuestRenamerOptions).GetProperty(item.Key);
                    if (property != null) field.Text = (string)property.GetValue(options) ?? "";
                }
            }
            _loadingQuestOptions = false;
        }

        private void SaveQuestApkRenamerOptions()
        {
            if (_loadingQuestOptions || _questOptionControls == null) return;
            var options = QuestRenamerSettings.Current;
            foreach (var item in _questOptionControls)
            {
                var property = typeof(QuestRenamerOptions).GetProperty(item.Key);
                if (property == null) continue;
                if (item.Value is ToggleSwitch toggle) property.SetValue(options, toggle.Checked);
                else if (item.Value is TextBox field) property.SetValue(options, field.Text);
            }
            QuestRenamerSettings.Save();
        }

        private void ShowQuestQuickStart()
        {
            MessageBox.Show(this, "Choose an APK or game folder and inspect it. Review the package ID, then build a separate signed copy. Source files are preserved by default. Connect a Quest in Rookie to install the build. Export and securely back up each signing identity to allow future updates.", "Quest APK Renamer quick start", MessageBoxButtons.OK, MessageBoxIcon.Information);
            QuestRenamerSettings.Current.TutorialSeen = true;
            QuestRenamerSettings.Save();
        }

        public void btnUploadDebug_click(object sender, EventArgs e)
        {
            if (File.Exists($"{_settings.CurrentLogPath}"))
            {
                string UUID = SideloaderUtilities.UUID();
                string debugLogPath = $"{Environment.CurrentDirectory}\\{UUID}.log";
                System.IO.File.Copy("debuglog.txt", debugLogPath);

                Clipboard.SetText(UUID);

                _ = RCLONE.runRcloneCommand_UploadConfig($"copy \"{debugLogPath}\" RSL-gameuploads:DebugLogs");
                _ = MessageBox.Show($"Your debug log has been copied to the server. ID: {UUID}");
            }
        }

        public void btnResetDebug_click(object sender, EventArgs e)
        {
            if (File.Exists($"{_settings.CurrentLogPath}"))
            {
                File.Delete($"{_settings.CurrentLogPath}");
            }

            if (File.Exists($"{Environment.CurrentDirectory}\\debuglog.txt"))
            {
                File.Delete($"{Environment.CurrentDirectory}\\debuglog.txt");
            }
        }

        private void applyButton_Click(object sender, EventArgs e)
        {
            // Parse bandwidth value
            var bandwidthInput = bandwidthLimitTextBox.Text;
            Regex regex = new Regex(@"^\d+(\.\d+)?$");

            if (regex.IsMatch(bandwidthInput) && float.TryParse(bandwidthInput, out float bandwidthLimit))
            {
                _settings.BandwidthLimit = bandwidthLimit;
            }
            else
            {
                MessageBox.Show("Please enter a valid number for the bandwidth limit.");
                return;
            }

            // Parse proxy values if proxy is enabled
            if (toggleProxy.Checked)
            {
                // Parse proxy address
                var proxyAddressInput = proxyAddressTextBox.Text;

                if (proxyAddressInput.StartsWith("http://"))
                {
                    proxyAddressInput = proxyAddressInput.Substring("http://".Length);
                }
                else if (proxyAddressInput.StartsWith("https://"))
                {
                    proxyAddressInput = proxyAddressInput.Substring("https://".Length);
                }

                if (proxyAddressInput.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                    IPAddress.TryParse(proxyAddressInput, out _))
                {
                    _settings.ProxyAddress = proxyAddressInput;
                }
                else
                {
                    MessageBox.Show("Please enter a valid address for the proxy.");
                }

                // Parse proxy port
                var proxyPortInput = proxyPortTextBox.Text;

                if (ushort.TryParse(proxyPortInput, out _))
                {
                    _settings.ProxyPort = proxyPortInput;
                }
                else
                {
                    MessageBox.Show("Please enter a valid port for the proxy.");
                }
            }

            SaveAllSettings();
            this.Close();
        }

        private void resetSettingsButton_Click(object sender, EventArgs e)
        {
            this.Close();
        }

        private void SettingsForm_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar == (char)Keys.Escape)
            {
                Close();
            }
        }

        private void SettingsForm_Leave(object sender, EventArgs e)
        {
            Close();
        }

        private void Form_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (Form.ModifierKeys == Keys.None && keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        private void toggleNoDeviceMode_CheckedChanged(object sender, EventArgs e)
        {
            // Update UI state only - settings saved on form close
            if (!toggleNoDeviceMode.Checked)
            {
                toggleDeleteAfterInstall.Checked = true;
                toggleDeleteAfterInstall.Enabled = true;
                lblDeleteAfterInstall.ForeColor = System.Drawing.Color.White;
            }
            else
            {
                toggleDeleteAfterInstall.SetCheckedSilent(false);
                toggleDeleteAfterInstall.Enabled = false;
                lblDeleteAfterInstall.ForeColor = System.Drawing.Color.FromArgb(100, 100, 100);
            }
        }

        private void toggleAutoReinstall_Click(object sender, EventArgs e)
        {
            if (toggleAutoReinstall.Checked)
            {
                DialogResult dialogResult = FlexibleMessageBox.Show(this,
                    "WARNING: This enables automatic reinstall when installs fail.\n\n" +
                    "Some games (less than 5%) don't allow access to their save data, " +
                    "which can lead to losing your progress.\n\n" +
                    "However, with this option enabled, you won't have to confirm reinstalls manually " +
                    "(ideal for queue installations).\n\n" +
                    "NOTE: If your USB/wireless ADB connection is slow, this may cause " +
                    "larger APK installations to fail.\n\nEnable anyway?",
                    "WARNING", MessageBoxButtons.OKCancel);

                if (dialogResult == DialogResult.Cancel)
                {
                    toggleAutoReinstall.SetCheckedSilent(false);
                }
            }
        }

        private void btnOpenDebug_Click(object sender, EventArgs e)
        {
            if (File.Exists($"{Environment.CurrentDirectory}\\debuglog.txt"))
            {
                _ = Process.Start($"{Environment.CurrentDirectory}\\debuglog.txt");
            }
        }

        private void setDownloadDirectory_Click(object sender, EventArgs e)
        {
            var dialog = new FolderSelectDialog
            {
                Title = "Select Download Folder",
                InitialDirectory = _settings.CustomDownloadDir && Directory.Exists(_settings.DownloadDir)
                    ? _settings.DownloadDir
                    : Environment.CurrentDirectory
            };

            if (dialog.Show(this.Handle))
            {
                _settings.CustomDownloadDir = true;
                _settings.DownloadDir = dialog.FileName;

                if (MainForm.isOffline)
                    Program.form.RescanLocalLibrary();
                else
                    Program.form.RefreshDownloadedState();
            }
        }

        private void setBackupDirectory_Click(object sender, EventArgs e)
        {
            var dialog = new FolderSelectDialog
            {
                Title = "Select Backup Folder",
                InitialDirectory = _settings.GetEffectiveBackupDir()
            };

            if (dialog.Show(this.Handle))
            {
                _settings.CustomBackupDir = true;
                _settings.BackupDir = dialog.FileName;
            }
        }

        private void openDownloadDirectory_Click(object sender, EventArgs e)
        {
            string pathToOpen = _settings.CustomDownloadDir ? _settings.DownloadDir : Environment.CurrentDirectory;
            MainForm.OpenDirectory(pathToOpen);
        }

        private void openBackupDirectory_Click(object sender, EventArgs e)
        {
            string pathToOpen = _settings.GetEffectiveBackupDir();
            MainForm.OpenDirectory(pathToOpen);
        }

        private void bandwidthLimitTextBox_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar) && (e.KeyChar != '.'))
            {
                e.Handled = true;
            }

            if ((e.KeyChar == '.') && ((sender as TextBox).Text.IndexOf('.') > -1))
            {
                e.Handled = true;
            }
        }
    }
}
