using FfrExport.Gui.Core;

namespace FfrExport.Gui;

/// <summary>
/// Modal prompt displayed when UE4SS cleanup or .usmap fetch receives needs_elevation (access denied).
/// Explains which file or folder was denied, shows an extra Low Integrity Level unblock hint when
/// running under Low IL, and offers explicit "Retry as Administrator" or "Cancel" actions.
/// </summary>
internal sealed class Ue4ssElevationDialog : Form
{
    private readonly Button _elevateButton;
    private readonly Button _cancelButton;

    internal bool RetryElevated { get; private set; }

    internal Ue4ssElevationDialog(
        string deniedPath,
        Font uiFont,
        Font boldUiFont)
        : this(
            new FetchElevationDialogContent(
                Title: L.Get("Cleanup_ElevationTitle"),
                Headline: L.Get("Cleanup_ElevationHeadline"),
                PathLabel: L.Get("Cleanup_ElevationPathLabel"),
                DeniedPathText: string.IsNullOrWhiteSpace(deniedPath) ? L.Get("Common_Unknown") : deniedPath,
                Explanation: L.Get("Cleanup_ElevationExplanation"),
                LowIntegrityHint: null,
                ElevateButtonText: L.Get("Cleanup_BtnElevateRetry"),
                CancelButtonText: L.Get("Gui_BtnCancel")),
            uiFont,
            boldUiFont)
    {
    }

    internal Ue4ssElevationDialog(
        FetchElevationDialogContent content,
        Font uiFont,
        Font boldUiFont)
    {
        ArgumentNullException.ThrowIfNull(content);

        var hasLowIlHint = !string.IsNullOrWhiteSpace(content.LowIntegrityHint);
        SuspendLayout();

        Text = content.Title;
        Font = uiFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(580, hasLowIlHint ? 365 : 265);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = hasLowIlHint ? 6 : 5,
            Padding = new Padding(14),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (hasLowIlHint)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headlineLabel = new Label
        {
            Text = content.Headline,
            Font = boldUiFont,
            ForeColor = Color.FromArgb(160, 85, 0),
            AutoSize = true,
            MaximumSize = new Size(548, 0),
            Margin = new Padding(0, 0, 0, 8),
        };

        var pathCaptionLabel = new Label
        {
            Text = content.PathLabel,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 3),
        };

        var pathTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            ReadOnly = true,
            BackColor = SystemColors.ControlLightLight,
            Text = string.IsNullOrWhiteSpace(content.DeniedPathText) ? L.Get("Common_Unknown") : content.DeniedPathText,
            Margin = new Padding(0, 0, 0, 10),
        };

        var explanationLabel = new Label
        {
            Text = content.Explanation,
            AutoSize = true,
            MaximumSize = new Size(548, 0),
            Margin = new Padding(0, 0, 0, 10),
        };

        Panel? lowIlPanel = null;
        if (hasLowIlHint)
        {
            lowIlPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.FromArgb(255, 248, 225),
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 0, 0, 10),
            };
            var lowIlLabel = new Label
            {
                Text = content.LowIntegrityHint!,
                Font = boldUiFont,
                ForeColor = Color.FromArgb(146, 64, 14),
                AutoSize = true,
                MaximumSize = new Size(524, 0),
                Dock = DockStyle.Fill,
            };
            lowIlPanel.Controls.Add(lowIlLabel);
        }

        var footerPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 0),
        };

        _cancelButton = new Button
        {
            Text = content.CancelButtonText,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 32),
            Padding = new Padding(10, 0, 10, 0),
            DialogResult = DialogResult.Cancel,
            Margin = new Padding(8, 0, 0, 0),
        };

        _elevateButton = new Button
        {
            Text = content.ElevateButtonText,
            Font = boldUiFont,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(168, 32),
            Padding = new Padding(10, 0, 10, 0),
            Margin = new Padding(0),
        };
        _elevateButton.Click += (_, _) =>
        {
            RetryElevated = true;
            DialogResult = DialogResult.OK;
            Close();
        };

        footerPanel.Controls.Add(_cancelButton);
        footerPanel.Controls.Add(_elevateButton);

        var row = 0;
        root.Controls.Add(headlineLabel, 0, row++);
        root.Controls.Add(pathCaptionLabel, 0, row++);
        root.Controls.Add(pathTextBox, 0, row++);
        root.Controls.Add(explanationLabel, 0, row++);
        if (lowIlPanel is not null)
        {
            root.Controls.Add(lowIlPanel, 0, row++);
        }

        root.Controls.Add(footerPanel, 0, row);
        Controls.Add(root);

        AcceptButton = _elevateButton;
        CancelButton = _cancelButton;

        ResumeLayout(false);
    }
}
