using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Theming;

namespace DiskLens.App.Views;

/// <summary>About DiskLens: version, runtime, elevation state.</summary>
internal sealed class AboutForm : Form
{
    public AboutForm()
    {
        Text = Loc.T(S.AboutTitle);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(420, 210);
        AppIcon.Apply(this);
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(16), WrapContents = false };
        var title = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        int logoSize = LogicalToDeviceUnits(40);
        if (AppIcon.Bitmap(logoSize) is Bitmap logo)
            title.Controls.Add(new PictureBox { Image = logo, Size = new Size(logoSize, logoSize), SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 0, 10, 0) });
        title.Controls.Add(new Label { Text = Loc.T(S.AppName), AutoSize = true, Font = new Font(Font.FontFamily, Font.Size * 1.8f, FontStyle.Bold), Anchor = AnchorStyles.Left, Margin = new Padding(0, LogicalToDeviceUnits(6), 0, 0) });
        flow.Controls.Add(title);
        flow.Controls.Add(new Label { Text = Loc.T(S.AboutText), AutoSize = true, Margin = new Padding(3, 6, 3, 3) });
        flow.Controls.Add(new Label { Text = Loc.F(S.AboutVersion, Loc.AppVersion), AutoSize = true });
        flow.Controls.Add(new Label { Text = Loc.F(S.AboutRuntime, Environment.Version), AutoSize = true });
        flow.Controls.Add(new Label { Text = ElevationService.IsElevated ? Loc.T(S.AboutElevated) : Loc.T(S.AboutNotElevated), AutoSize = true });
        var ok = new Button { Text = Loc.T(S.Ok), DialogResult = DialogResult.OK, AutoSize = true, Anchor = AnchorStyles.Right };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.Add(ok);
        Controls.Add(flow);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = ok;
        ThemeManager.ApplyToForm(this);
    }
}
