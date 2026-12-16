using AndroidSideloader.Utilities;
using JR.Utils.GUI.Forms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AndroidSideloader
{
    public partial class AdbCommandForm : Form
    {
        private const int FormWidth = 720;
        private const int SideMargin = 24;
        private const int SendWidth = 150;
        private const int TerminalHeaderTop = 116;
        private const int TerminalHeight = 220;
        private const int CategoryColumnWidth = 110;
        private const int QuickButtonHeight = 26;
        private const int QuickButtonGap = 6;

        private static readonly SettingsManager settings = SettingsManager.Instance;
        private static readonly Color DimText = Color.FromArgb(120, 120, 120);

        private readonly List<KeyValuePair<RoundButton, QuickCommand>> quickButtons = new List<KeyValuePair<RoundButton, QuickCommand>>();
        private readonly List<KeyValuePair<RoundButton, CustomQuickCommand>> customButtons = new List<KeyValuePair<RoundButton, CustomQuickCommand>>();
        private readonly List<Control> customControls = new List<Control>();  // the CUSTOM row, rebuilt on change
        private ContextMenuStrip customMenu;
        private int builtInHeight;      // height of the built-in rows in pnlQuick
        private RoundButton btnToggleUpdates;
        private bool? hasDevice;        // null until the device check finishes
        private bool? updatesDisabled;  // true = OS updates disabled, false = enabled, null = unknown
        private bool busy;              // a command is running
        // Section state is kept here: Control.Visible reads false until the form is shown
        private bool terminalOpen;
        private bool quickOpen;

        public AdbCommandForm()
        {
            InitializeComponent();
            BuildQuickCommands();
            quickOpen = settings.AdbQuickCommandsExpanded;
            Relayout();

            // Use same icon as the executable
            this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            this.ShowIcon = true; // Enable icon
        }

        private void InitializeComponent()
        {
            this.components = new Container();
            this.toolTip = new ToolTip(this.components);
            this.lblTitle = new Label();
            this.txtCommand = new TextBox();
            this.btnSend = new RoundButton();
            this.btnClose = new RoundButton();
            this.separator = new Panel();
            this.lblHint = new Label();
            this.lnkTerminal = new LinkLabel();
            this.lnkClear = new LinkLabel();
            this.txtOutput = new TextBox();
            this.lnkQuick = new LinkLabel();
            this.pnlQuick = new Panel();
            this.SuspendLayout();
            //
            // toolTip
            //
            this.toolTip.AutoPopDelay = 15000;
            this.toolTip.InitialDelay = 400;
            //
            // lblTitle
            //
            this.lblTitle.AutoSize = true;
            this.lblTitle.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            this.lblTitle.ForeColor = Color.FromArgb(93, 203, 173);
            this.lblTitle.Location = new Point(20, 15);
            this.lblTitle.Name = "lblTitle";
            this.lblTitle.Size = new Size(140, 20);
            this.lblTitle.TabIndex = 0;
            this.lblTitle.Text = "Run ADB Command";
            //
            // txtCommand
            //
            this.txtCommand.BackColor = Color.FromArgb(40, 44, 52);
            this.txtCommand.BorderStyle = BorderStyle.FixedSingle;
            this.txtCommand.Font = new Font("Consolas", 10F);
            this.txtCommand.ForeColor = Color.White;
            this.txtCommand.Location = new Point(SideMargin, 50);
            this.txtCommand.Name = "txtCommand";
            this.txtCommand.Size = new Size(FormWidth - 2 * SideMargin - SendWidth - 10, 23);
            this.txtCommand.TabIndex = 1;
            //
            // btnSend
            //
            this.btnSend.Active1 = Color.FromArgb(113, 223, 193);
            this.btnSend.Active2 = Color.FromArgb(113, 223, 193);
            this.btnSend.BackColor = Color.Transparent;
            this.btnSend.Cursor = Cursors.Hand;
            this.btnSend.Disabled1 = Color.FromArgb(32, 35, 45);
            this.btnSend.Disabled2 = Color.FromArgb(25, 28, 35);
            this.btnSend.DisabledStrokeColor = Color.FromArgb(50, 55, 65);
            this.btnSend.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            this.btnSend.ForeColor = Color.FromArgb(20, 24, 29);
            this.btnSend.Inactive1 = Color.FromArgb(93, 203, 173);
            this.btnSend.Inactive2 = Color.FromArgb(93, 203, 173);
            this.btnSend.Location = new Point(FormWidth - SideMargin - SendWidth, 47);
            this.btnSend.Name = "btnSend";
            this.btnSend.Radius = 5;
            this.btnSend.Size = new Size(SendWidth, 29);
            this.btnSend.Stroke = false;
            this.btnSend.StrokeColor = Color.FromArgb(93, 203, 173);
            this.btnSend.TabIndex = 2;
            this.btnSend.Text = "SEND COMMAND";
            this.btnSend.Transparency = false;
            this.btnSend.Click += BtnSend_Click;
            //
            // lblHint
            //
            this.lblHint.AutoSize = true;
            this.lblHint.Font = new Font("Segoe UI", 8F);
            this.lblHint.ForeColor = DimText;
            this.lblHint.Location = new Point(SideMargin, 78);
            this.lblHint.Name = "lblHint";
            this.lblHint.Size = new Size(200, 13);
            this.lblHint.TabIndex = 3;
            this.lblHint.Text = "Start with \"adb\", e.g. adb shell pm list packages";
            //
            // separator
            //
            this.separator.BackColor = Color.FromArgb(50, 55, 65);
            this.separator.Location = new Point(20, 105);
            this.separator.Name = "separator";
            this.separator.Size = new Size(FormWidth - 40, 1);
            this.separator.TabIndex = 4;
            //
            // lnkTerminal
            //
            StyleSectionLink(this.lnkTerminal);
            this.lnkTerminal.Location = new Point(20, TerminalHeaderTop);
            this.lnkTerminal.Name = "lnkTerminal";
            this.lnkTerminal.TabIndex = 5;
            this.lnkTerminal.LinkClicked += LnkTerminal_LinkClicked;
            //
            // lnkClear
            //
            StyleSectionLink(this.lnkClear);
            this.lnkClear.Font = new Font("Segoe UI", 8F);
            this.lnkClear.LinkColor = DimText;
            this.lnkClear.Name = "lnkClear";
            this.lnkClear.TabIndex = 6;
            this.lnkClear.Text = "Clear";
            this.lnkClear.LinkClicked += (s, e) => txtOutput.Clear();
            //
            // txtOutput
            //
            this.txtOutput.BackColor = Color.FromArgb(12, 14, 18);
            this.txtOutput.BorderStyle = BorderStyle.FixedSingle;
            this.txtOutput.Font = new Font("Consolas", 9F);
            this.txtOutput.ForeColor = Color.FromArgb(210, 215, 220);
            this.txtOutput.Location = new Point(SideMargin, TerminalHeaderTop + 24);
            this.txtOutput.MaxLength = 0;
            this.txtOutput.Multiline = true;
            this.txtOutput.Name = "txtOutput";
            this.txtOutput.ReadOnly = true;
            this.txtOutput.ScrollBars = ScrollBars.Vertical;
            this.txtOutput.Size = new Size(FormWidth - 2 * SideMargin, TerminalHeight);
            this.txtOutput.TabIndex = 7;
            this.txtOutput.Visible = false;
            this.txtOutput.WordWrap = true;
            //
            // lnkQuick
            //
            StyleSectionLink(this.lnkQuick);
            this.lnkQuick.Name = "lnkQuick";
            this.lnkQuick.TabIndex = 8;
            this.lnkQuick.LinkClicked += LnkQuick_LinkClicked;
            //
            // pnlQuick
            //
            this.pnlQuick.BackColor = Color.Transparent;
            this.pnlQuick.Location = new Point(SideMargin, 0);
            this.pnlQuick.Name = "pnlQuick";
            this.pnlQuick.Size = new Size(FormWidth - 2 * SideMargin, 0);
            this.pnlQuick.TabIndex = 9;
            //
            // btnClose
            //
            this.btnClose.Active1 = Color.FromArgb(60, 65, 75);
            this.btnClose.Active2 = Color.FromArgb(60, 65, 75);
            this.btnClose.BackColor = Color.Transparent;
            this.btnClose.Cursor = Cursors.Hand;
            this.btnClose.DialogResult = DialogResult.Cancel;
            this.btnClose.Disabled1 = Color.FromArgb(32, 35, 45);
            this.btnClose.Disabled2 = Color.FromArgb(25, 28, 35);
            this.btnClose.DisabledStrokeColor = Color.FromArgb(50, 55, 65);
            this.btnClose.Font = new Font("Segoe UI", 9F);
            this.btnClose.ForeColor = Color.White;
            this.btnClose.Inactive1 = Color.FromArgb(50, 55, 65);
            this.btnClose.Inactive2 = Color.FromArgb(50, 55, 65);
            this.btnClose.Location = new Point(SideMargin, 0);
            this.btnClose.Name = "btnClose";
            this.btnClose.Radius = 5;
            this.btnClose.Size = new Size(FormWidth - 2 * SideMargin, 30);
            this.btnClose.Stroke = true;
            this.btnClose.StrokeColor = Color.FromArgb(74, 74, 74);
            this.btnClose.TabIndex = 10;
            this.btnClose.Text = "Close";
            this.btnClose.Transparency = false;
            this.btnClose.Click += BtnClose_Click;
            //
            // AdbCommandForm
            //
            this.AcceptButton = this.btnSend;
            this.AutoScaleDimensions = new SizeF(6F, 13F);
            this.AutoScaleMode = AutoScaleMode.Font;
            this.BackColor = Color.FromArgb(20, 24, 29);
            this.CancelButton = this.btnClose;
            this.ClientSize = new Size(FormWidth, 250);
            this.Controls.Add(this.lblTitle);
            this.Controls.Add(this.txtCommand);
            this.Controls.Add(this.btnSend);
            this.Controls.Add(this.lblHint);
            this.Controls.Add(this.separator);
            this.Controls.Add(this.lnkTerminal);
            this.Controls.Add(this.lnkClear);
            this.Controls.Add(this.txtOutput);
            this.Controls.Add(this.lnkQuick);
            this.Controls.Add(this.pnlQuick);
            this.Controls.Add(this.btnClose);
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.Name = "AdbCommandForm";
            this.ShowIcon = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.Text = "ADB Command";
            this.Load += AdbCommandForm_Load;
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        private static void StyleSectionLink(LinkLabel link)
        {
            link.ActiveLinkColor = Color.FromArgb(113, 223, 193);
            link.AutoSize = true;
            link.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.LinkColor = Color.FromArgb(93, 203, 173);
            link.TabStop = true;
        }

        private static RoundButton NewQuickButton(string text, Font font, int x, int y, int width, int tabIndex)
        {
            return new RoundButton
            {
                Active1 = Color.FromArgb(50, 55, 65),
                Active2 = Color.FromArgb(50, 55, 65),
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand,
                Disabled1 = Color.FromArgb(32, 35, 45),
                Disabled2 = Color.FromArgb(25, 28, 35),
                DisabledStrokeColor = Color.FromArgb(50, 55, 65),
                Enabled = false,
                Font = font,
                ForeColor = DimText,
                Inactive1 = Color.FromArgb(40, 44, 52),
                Inactive2 = Color.FromArgb(40, 44, 52),
                Location = new Point(x, y),
                Radius = 5,
                Size = new Size(width, QuickButtonHeight),
                Stroke = true,
                StrokeColor = Color.FromArgb(60, 65, 75),
                TabIndex = tabIndex,
                TabStop = true,
                Text = text,
                Transparency = false,
            };
        }

        // One row per category: its name on the left, its buttons wrapping to the right.
        // The OS-updates toggle leads the UPDATES row.
        private void BuildQuickCommands()
        {
            pnlQuick.SuspendLayout();
            int buttonsLeft = CategoryColumnWidth;
            int buttonsRight = pnlQuick.Width;
            int y = 0;
            int x = buttonsLeft;
            int tabIndex = 0;
            string currentCategory = null;
            var buttonFont = new Font("Segoe UI", 8F, FontStyle.Bold);
            var categoryFont = new Font("Segoe UI", 7.5F, FontStyle.Bold);

            // Places a button of the given width, wrapping to a new row when it doesn't fit
            Point NextSlot(int width)
            {
                if (x > buttonsLeft && x + width > buttonsRight)
                {
                    x = buttonsLeft;
                    y += QuickButtonHeight + QuickButtonGap;
                }
                var slot = new Point(x, y);
                x += width + QuickButtonGap;
                return slot;
            }

            foreach (QuickCommand command in QuickCommands.All)
            {
                if (command.Category != currentCategory)
                {
                    if (currentCategory != null)
                    {
                        y += QuickButtonHeight + QuickButtonGap + 4;
                    }
                    currentCategory = command.Category;
                    x = buttonsLeft;

                    pnlQuick.Controls.Add(new Label
                    {
                        AutoSize = false,
                        Font = categoryFont,
                        ForeColor = DimText,
                        Location = new Point(0, y),
                        Size = new Size(CategoryColumnWidth - 8, QuickButtonHeight),
                        Text = command.Category,
                        TextAlign = ContentAlignment.MiddleLeft,
                    });

                    if (command.Category == "UPDATES")
                    {
                        int toggleWidth = 18 + Math.Max(
                            TextRenderer.MeasureText("OS UPDATES: CHECKING…", buttonFont).Width,
                            TextRenderer.MeasureText("DISABLE OS UPDATES", buttonFont).Width);
                        btnToggleUpdates = NewQuickButton("OS UPDATES: CHECKING…", buttonFont, 0, 0, toggleWidth, tabIndex++);
                        btnToggleUpdates.Location = NextSlot(toggleWidth);
                        btnToggleUpdates.Click += BtnToggleUpdates_Click;
                        toolTip.SetToolTip(btnToggleUpdates, "Checking whether OS updates are on…");
                        pnlQuick.Controls.Add(btnToggleUpdates);
                    }
                }

                int width = Math.Max(56, TextRenderer.MeasureText(command.Label, buttonFont).Width + 18);
                Point location = NextSlot(width);
                RoundButton button = NewQuickButton(command.Label, buttonFont, location.X, location.Y, width, tabIndex++);
                toolTip.SetToolTip(button, command.Tooltip + "\n\nadb " + ProcessArgs.Join(command.Args));
                button.Click += QuickButton_Click;
                quickButtons.Add(new KeyValuePair<RoundButton, QuickCommand>(button, command));
                pnlQuick.Controls.Add(button);
            }

            builtInHeight = y + QuickButtonHeight;
            pnlQuick.ResumeLayout(false);
            BuildCustomRow();
        }

        // The CUSTOM row after the built-ins: the user's saved commands and "+ ADD".
        // Rebuilt whenever a command is added, edited or deleted.
        private void BuildCustomRow()
        {
            pnlQuick.SuspendLayout();
            foreach (Control control in customControls)
            {
                toolTip.SetToolTip(control, null);
                pnlQuick.Controls.Remove(control);
                control.Dispose();
            }
            customControls.Clear();
            customButtons.Clear();

            if (customMenu == null)
            {
                customMenu = new ContextMenuStrip(components)
                {
                    BackColor = Color.FromArgb(40, 42, 48),
                    ForeColor = Color.White,
                    ShowImageMargin = false,
                    Renderer = new MainForm.CenteredMenuRenderer(),
                };
                customMenu.Items.Add("Edit…", null, CustomEdit_Click);
                customMenu.Items.Add("Delete", null, CustomDelete_Click);
            }

            int buttonsLeft = CategoryColumnWidth;
            int buttonsRight = pnlQuick.Width;
            int y = builtInHeight + QuickButtonGap + 4;
            int x = buttonsLeft;
            int tabIndex = quickButtons.Count + 1;
            var buttonFont = new Font("Segoe UI", 8F, FontStyle.Bold);

            Point NextSlot(int width)
            {
                if (x > buttonsLeft && x + width > buttonsRight)
                {
                    x = buttonsLeft;
                    y += QuickButtonHeight + QuickButtonGap;
                }
                var slot = new Point(x, y);
                x += width + QuickButtonGap;
                return slot;
            }

            var categoryLabel = new Label
            {
                AutoSize = false,
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                ForeColor = DimText,
                Location = new Point(0, y),
                Size = new Size(CategoryColumnWidth - 8, QuickButtonHeight),
                Text = "CUSTOM",
                TextAlign = ContentAlignment.MiddleLeft,
            };
            customControls.Add(categoryLabel);

            foreach (CustomQuickCommand command in settings.CustomQuickCommands)
            {
                int width = Math.Min(buttonsRight - buttonsLeft,
                    Math.Max(56, TextRenderer.MeasureText(command.Label, buttonFont).Width + 18));
                Point location = NextSlot(width);
                RoundButton button = NewQuickButton(command.Label, buttonFont, location.X, location.Y, width, tabIndex++);
                button.ContextMenuStrip = customMenu;
                toolTip.SetToolTip(button, "Your command. Right-click to edit or delete it.\n\n" + command.Command);
                button.Click += CustomButton_Click;
                customButtons.Add(new KeyValuePair<RoundButton, CustomQuickCommand>(button, command));
                customControls.Add(button);
            }

            string addText = "+ ADD";
            int addWidth = Math.Max(56, TextRenderer.MeasureText(addText, buttonFont).Width + 18);
            Point addLocation = NextSlot(addWidth);
            RoundButton btnAdd = NewQuickButton(addText, buttonFont, addLocation.X, addLocation.Y, addWidth, tabIndex);
            SetButtonEnabled(btnAdd, true);
            toolTip.SetToolTip(btnAdd, settings.CustomQuickCommands.Length >= QuickCommands.MaxCustomCommands
                ? $"You have the maximum of {QuickCommands.MaxCustomCommands} custom commands."
                : "Save a command of your own as a button here.\nIt starts with the command in the box above.");
            btnAdd.Click += CustomAdd_Click;
            customControls.Add(btnAdd);

            pnlQuick.Controls.AddRange(customControls.ToArray());
            pnlQuick.Height = y + QuickButtonHeight;
            pnlQuick.ResumeLayout(false);
            UpdateButtons();
        }

        // Stacks the terminal and quick-command sections and sizes the window to fit
        private void Relayout()
        {
            SuspendLayout();
            txtOutput.Visible = terminalOpen;
            pnlQuick.Visible = quickOpen;
            lnkTerminal.Text = (terminalOpen ? "▾" : "▸") + " TERMINAL";
            lnkClear.Visible = terminalOpen;
            lnkClear.Location = new Point(FormWidth - SideMargin - lnkClear.PreferredWidth, TerminalHeaderTop + 2);

            int y = TerminalHeaderTop + 24;
            if (terminalOpen)
            {
                txtOutput.Top = y;
                y += txtOutput.Height + 10;
            }

            lnkQuick.Text = (quickOpen ? "▾" : "▸") + " QUICK COMMANDS";
            lnkQuick.Location = new Point(20, y);
            y += 26;
            if (quickOpen)
            {
                pnlQuick.Top = y;
                y += pnlQuick.Height + 14;
            }
            else
            {
                y += 4;
            }

            btnClose.Top = y;
            ClientSize = new Size(FormWidth, y + btnClose.Height + 20);
            ResumeLayout(false);

            // Growing the window must not push it off the bottom of the screen
            if (IsHandleCreated)
            {
                Rectangle area = Screen.FromControl(this).WorkingArea;
                if (Bottom > area.Bottom)
                {
                    Top = Math.Max(area.Top, area.Bottom - Height);
                }
            }
        }

        private void LnkTerminal_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            terminalOpen = !terminalOpen;
            Relayout();
        }

        private void LnkQuick_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            quickOpen = !quickOpen;
            Relayout();
            settings.AdbQuickCommandsExpanded = quickOpen;
            settings.Save();
        }

        private async void AdbCommandForm_Load(object sender, EventArgs e)
        {
            txtCommand.Focus();

            bool? disabled = await Task.Run(() => ADB.AreOsUpdatesDisabled());
            if (IsDisposed)
            {
                return;
            }
            hasDevice = disabled != null;
            SetUpdatesState(disabled);
        }

        private void SetUpdatesState(bool? disabled)
        {
            updatesDisabled = disabled;
            btnToggleUpdates.Text = disabled == null ? "OS UPDATES: UNKNOWN"
                : disabled.Value ? "ENABLE OS UPDATES" : "DISABLE OS UPDATES";
            toolTip.SetToolTip(btnToggleUpdates, disabled == null
                ? "OS update state unknown (no device)."
                : $"OS updates are currently {(disabled.Value ? "Off" : "On")}.\n\n" +
                  $"Toggles {ADB.OsUpdaterPackage} with pm {(disabled.Value ? "enable" : "disable-user")}.");
            UpdateButtons();
        }

        // Device commands are disabled without a headset, and every command is disabled while one runs
        private void UpdateButtons()
        {
            foreach (var entry in quickButtons)
            {
                SetButtonEnabled(entry.Key, !busy && (!entry.Value.NeedsDevice || hasDevice == true));
            }
            // Like Send, custom commands don't need a device (they may be host-side)
            foreach (var entry in customButtons)
            {
                SetButtonEnabled(entry.Key, !busy);
            }
            if (btnToggleUpdates != null)
            {
                SetButtonEnabled(btnToggleUpdates, !busy && updatesDisabled != null);
            }
            btnSend.Enabled = !busy;
        }

        private static void SetButtonEnabled(RoundButton button, bool enabled)
        {
            button.Enabled = enabled;
            button.ForeColor = enabled ? Color.White : DimText;
        }

        private void AppendTerminal(string text)
        {
            if (!terminalOpen)
            {
                terminalOpen = true;
                Relayout();
            }
            string normalized = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            txtOutput.AppendText(normalized + "\r\n");
        }

        /// <summary>
        /// Runs adb off the UI thread and prints the command and its output in the terminal.
        /// Returns null if the window was closed while it ran.
        /// </summary>
        private async Task<ProcessOutput> RunInTerminalAsync(string label, IList<string> args, Func<string, string> formatOutput = null)
        {
            string originalTitle = Text;
            busy = true;
            UpdateButtons();
            Text = $"ADB Command – running {label}…";
            AppendTerminal((txtOutput.TextLength > 0 ? "\r\n" : "") + "> adb " + ProcessArgs.Join(args));

            ProcessOutput result;
            try
            {
                if (ADB.AutomaticPackageRenamingEnabled && args.Count > 0 &&
                    (string.Equals(args[0], "install", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "install-multiple", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "install-multi-package", StringComparison.OrdinalIgnoreCase)))
                {
                    result = await Task.Run(() => Sideloader.RunAutomaticPackageInstallCommand(new List<string>(args), Environment.CurrentDirectory));
                }
                else if (ADB.AutomaticPackageRenamingEnabled && Sideloader.IsIndirectPackageInstallCommand(args))
                {
                    result = new ProcessOutput("", "Automatic package renaming cannot safely process APKs installed through shell package-manager commands. The command was blocked; no APK was installed. Use Rookie's supported single-APK install path.\n");
                }
                else
                {
                    // Typed and quick commands may run as long as they like (e.g. logcat)
                    result = await Task.Run(() => ADB.RunAdbArgs(args, timeoutMs: ADB.NoTimeout));
                }
            }
            finally
            {
                busy = false;
                if (!IsDisposed)
                {
                    Text = originalTitle;
                    UpdateButtons();
                }
            }
            if (IsDisposed)
            {
                return null;
            }

            string output = formatOutput != null ? formatOutput(result.Output) : result.Output.Trim();
            string error = result.Error.Trim();
            if (output.Length > 0)
            {
                AppendTerminal(output);
            }
            if (error.Length > 0)
            {
                AppendTerminal(error);
            }
            if (output.Length == 0 && error.Length == 0)
            {
                AppendTerminal("(no output)");
            }
            return result;
        }

        private async void BtnSend_Click(object sender, EventArgs e)
        {
            if (busy || string.IsNullOrWhiteSpace(txtCommand.Text))
            {
                return;
            }

            if (!ADB.ParseAdbCommandLine(txtCommand.Text, out List<string> adbArgs, out string parseError))
            {
                AppendTerminal((txtOutput.TextLength > 0 ? "\r\n" : "") + "> " + txtCommand.Text.Trim() + "\r\n" + parseError);
                return;
            }

            _ = await RunInTerminalAsync("command", adbArgs);
            if (!IsDisposed)
            {
                txtCommand.Focus();
                txtCommand.SelectAll();
            }
        }

        // Runs a quick command in the terminal; asks first for the risky ones
        private async void QuickButton_Click(object sender, EventArgs e)
        {
            QuickCommand command = quickButtons.Find(entry => entry.Key == sender).Value;
            if (busy || command == null)
            {
                return;
            }

            if (command.Confirm != null &&
                FlexibleMessageBox.Show(this, command.Confirm, command.Label, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            _ = await RunInTerminalAsync(command.Label, command.Args, command.FormatOutput);
        }

        // Runs a saved command through the same parser as Send; asks first if it matches a risky built-in
        private async void CustomButton_Click(object sender, EventArgs e)
        {
            CustomQuickCommand command = customButtons.Find(entry => entry.Key == sender).Value;
            if (busy || command == null)
            {
                return;
            }

            if (!ADB.ParseAdbCommandLine(command.Command, out List<string> adbArgs, out string parseError))
            {
                AppendTerminal((txtOutput.TextLength > 0 ? "\r\n" : "") + "> " + command.Command + "\r\n" + parseError);
                return;
            }

            string confirm = QuickCommands.ConfirmForCustom(adbArgs);
            if (confirm != null &&
                FlexibleMessageBox.Show(this, confirm, command.Label, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            _ = await RunInTerminalAsync(command.Label, adbArgs);
        }

        private void CustomAdd_Click(object sender, EventArgs e)
        {
            if (settings.CustomQuickCommands.Length >= QuickCommands.MaxCustomCommands)
            {
                _ = FlexibleMessageBox.Show(this,
                    $"You already have {QuickCommands.MaxCustomCommands} custom commands. Delete one to add another.",
                    "Custom commands", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dialog = new CustomQuickCommandForm("Add Custom Command", "", txtCommand.Text.Trim()))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                var list = new List<CustomQuickCommand>(settings.CustomQuickCommands)
                {
                    new CustomQuickCommand { Id = Guid.NewGuid().ToString("N"), Label = dialog.CommandLabel, Command = dialog.CommandText }
                };
                SaveCustomCommands(list);
            }
        }

        private CustomQuickCommand CustomCommandFromMenu()
        {
            Control source = customMenu.SourceControl;
            return customButtons.Find(entry => entry.Key == source).Value;
        }

        private void CustomEdit_Click(object sender, EventArgs e)
        {
            CustomQuickCommand command = CustomCommandFromMenu();
            if (command == null)
            {
                return;
            }

            using (var dialog = new CustomQuickCommandForm("Edit Custom Command", command.Label, command.Command))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                var list = new List<CustomQuickCommand>(settings.CustomQuickCommands);
                int index = list.FindIndex(c => c.Id == command.Id);
                if (index < 0)
                {
                    return;
                }
                list[index] = new CustomQuickCommand { Id = command.Id, Label = dialog.CommandLabel, Command = dialog.CommandText };
                SaveCustomCommands(list);
            }
        }

        private void CustomDelete_Click(object sender, EventArgs e)
        {
            CustomQuickCommand command = CustomCommandFromMenu();
            if (command == null ||
                FlexibleMessageBox.Show(this, $"Delete the custom command \"{command.Label}\"?\n\n{command.Command}",
                    "Delete Custom Command", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            var list = new List<CustomQuickCommand>(settings.CustomQuickCommands);
            _ = list.RemoveAll(c => c.Id == command.Id);
            SaveCustomCommands(list);
        }

        private void SaveCustomCommands(List<CustomQuickCommand> list)
        {
            settings.CustomQuickCommands = list.ToArray();
            settings.Save();
            BuildCustomRow();
            Relayout();
        }

        private async void BtnToggleUpdates_Click(object sender, EventArgs e)
        {
            bool? wasDisabled = updatesDisabled;
            if (busy || wasDisabled == null)
            {
                return;
            }

            string deviceCommand = wasDisabled.Value
                ? "pm enable " + ADB.OsUpdaterPackage
                : "pm disable-user --user 0 " + ADB.OsUpdaterPackage;
            ProcessOutput result = await RunInTerminalAsync("OS updates toggle", new[] { "shell", deviceCommand });
            if (result == null)
            {
                return;
            }

            // Report the state read back from the device, not guessed from the command
            busy = true;
            UpdateButtons();
            bool? isNowDisabled = await Task.Run(() => ADB.AreOsUpdatesDisabled());
            busy = false;
            if (IsDisposed)
            {
                return;
            }

            if (isNowDisabled == null)
            {
                AppendTerminal("Couldn't read the OS update state after the command.");
            }
            else if (isNowDisabled == wasDisabled && result.Error.Contains("protected package"))
            {
                // Newer Quest OS versions refuse to disable the updater
                AppendTerminal("Your headset's OS doesn't allow disabling OS updates " +
                    $"({ADB.OsUpdaterPackage} is a protected package). OS updates are still enabled.");
            }
            else if (isNowDisabled == wasDisabled)
            {
                AppendTerminal($"The command may have failed: OS updates are still {(isNowDisabled.Value ? "disabled" : "enabled")}.");
            }
            else
            {
                AppendTerminal($"OS updates are now {(isNowDisabled.Value ? "disabled" : "enabled")}.");
            }

            // Keep the last known state if the read failed, so the button stays usable
            SetUpdatesState(isNowDisabled ?? wasDisabled);
        }

        private void BtnClose_Click(object sender, EventArgs e)
        {
            this.DialogResult = DialogResult.Cancel;
            this.Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                components?.Dispose();
            }
            base.Dispose(disposing);
        }

        private IContainer components;
        private ToolTip toolTip;
        private Label lblTitle;
        private TextBox txtCommand;
        private Label lblHint;
        private Panel separator;
        private LinkLabel lnkTerminal;
        private LinkLabel lnkClear;
        private TextBox txtOutput;
        private LinkLabel lnkQuick;
        private Panel pnlQuick;
        private RoundButton btnSend;
        private RoundButton btnClose;
    }
}
