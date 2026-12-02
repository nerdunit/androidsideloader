using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace AndroidSideloader
{
    /// <summary>
    /// Asks for a label and an adb command for a custom quick command.
    /// </summary>
    public partial class CustomQuickCommandForm : Form
    {
        private const int FormWidth = 520;
        private const int SideMargin = 24;
        private static readonly Color DimText = Color.FromArgb(120, 120, 120);

        public string CommandLabel => txtLabel.Text.Trim();
        public string CommandText => txtCommand.Text.Trim();

        public CustomQuickCommandForm(string title, string label, string command)
        {
            InitializeComponent();
            Text = title;
            lblTitle.Text = title;
            txtLabel.Text = label ?? "";
            txtCommand.Text = command ?? "";
            this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            this.ShowIcon = true;
        }

        private static Label NewFieldLabel(string text, int y)
        {
            return new Label
            {
                AutoSize = true,
                Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                ForeColor = DimText,
                Location = new Point(SideMargin, y),
                Text = text,
            };
        }

        private static TextBox NewTextBox(int y, int maxLength)
        {
            return new TextBox
            {
                BackColor = Color.FromArgb(40, 44, 52),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 10F),
                ForeColor = Color.White,
                Location = new Point(SideMargin, y),
                MaxLength = maxLength,
                Size = new Size(FormWidth - 2 * SideMargin, 23),
            };
        }

        private static RoundButton NewButton(string text, bool primary, int x, int width)
        {
            Color fill = primary ? Color.FromArgb(93, 203, 173) : Color.FromArgb(50, 55, 65);
            Color active = primary ? Color.FromArgb(113, 223, 193) : Color.FromArgb(60, 65, 75);
            return new RoundButton
            {
                Active1 = active,
                Active2 = active,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand,
                Disabled1 = Color.FromArgb(32, 35, 45),
                Disabled2 = Color.FromArgb(25, 28, 35),
                DisabledStrokeColor = Color.FromArgb(50, 55, 65),
                Font = new Font("Segoe UI", 9F, primary ? FontStyle.Bold : FontStyle.Regular),
                ForeColor = primary ? Color.FromArgb(20, 24, 29) : Color.White,
                Inactive1 = fill,
                Inactive2 = fill,
                Location = new Point(x, 0),
                Radius = 5,
                Size = new Size(width, 30),
                Stroke = !primary,
                StrokeColor = Color.FromArgb(74, 74, 74),
                Text = text,
                Transparency = false,
            };
        }

        private void InitializeComponent()
        {
            this.components = new Container();
            this.SuspendLayout();

            this.lblTitle = new Label
            {
                AutoSize = true,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(93, 203, 173),
                Location = new Point(20, 15),
            };

            Label lblLabel = NewFieldLabel($"LABEL (up to {QuickCommands.MaxCustomLabelLength} characters)", 50);
            this.txtLabel = NewTextBox(68, QuickCommands.MaxCustomLabelLength);
            this.txtLabel.TabIndex = 0;

            Label lblCommand = NewFieldLabel("COMMAND", 102);
            this.txtCommand = NewTextBox(120, QuickCommands.MaxCustomCommandLength);
            this.txtCommand.TabIndex = 1;

            this.lblError = new Label
            {
                AutoSize = false,
                Font = new Font("Segoe UI", 8F),
                ForeColor = DimText,
                Location = new Point(SideMargin, 146),
                Size = new Size(FormWidth - 2 * SideMargin, 32),
                Text = "Start with \"adb\", e.g. adb shell getprop ro.build.version.release",
            };

            int buttonWidth = (FormWidth - 2 * SideMargin - 10) / 2;
            this.btnSave = NewButton("Save", true, SideMargin, buttonWidth);
            this.btnSave.Top = 186;
            this.btnSave.TabIndex = 2;
            this.btnSave.Click += BtnSave_Click;

            this.btnCancel = NewButton("Cancel", false, FormWidth - SideMargin - buttonWidth, buttonWidth);
            this.btnCancel.Top = 186;
            this.btnCancel.TabIndex = 3;
            // RoundButton ignores DialogResult, so close explicitly (Esc goes through PerformClick, so it lands here too)
            this.btnCancel.Click += (s, e) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            this.AcceptButton = this.btnSave;
            this.AutoScaleDimensions = new SizeF(6F, 13F);
            this.AutoScaleMode = AutoScaleMode.Font;
            this.BackColor = Color.FromArgb(20, 24, 29);
            this.CancelButton = this.btnCancel;
            this.ClientSize = new Size(FormWidth, 236);
            this.Controls.Add(this.lblTitle);
            this.Controls.Add(lblLabel);
            this.Controls.Add(this.txtLabel);
            this.Controls.Add(lblCommand);
            this.Controls.Add(this.txtCommand);
            this.Controls.Add(this.lblError);
            this.Controls.Add(this.btnSave);
            this.Controls.Add(this.btnCancel);
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.Name = "CustomQuickCommandForm";
            this.ShowIcon = false;
            this.ShowInTaskbar = false;
            this.StartPosition = FormStartPosition.CenterParent;
            this.Shown += (s, e) => (txtLabel.TextLength == 0 ? txtLabel : txtCommand).Focus();
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        private void BtnSave_Click(object sender, EventArgs e)
        {
            string error = QuickCommands.ValidateCustom(CommandLabel, CommandText);
            if (error != null)
            {
                lblError.ForeColor = Color.FromArgb(230, 110, 110);
                lblError.Text = error;
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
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
        private Label lblTitle;
        private TextBox txtLabel;
        private TextBox txtCommand;
        private Label lblError;
        private RoundButton btnSave;
        private RoundButton btnCancel;
    }
}
