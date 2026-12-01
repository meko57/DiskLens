using DiskLens.App.Interop;
using DiskLens.App.Settings;
using Microsoft.Win32;

namespace DiskLens.App.Theming;

/// <summary>
/// Light / Dark / System theme. Custom controls paint from <see cref="Current"/>; standard controls get
/// <see cref="Application.SetColorMode"/>; title bars get DWMWA_USE_IMMERSIVE_DARK_MODE; ToolStrips get
/// <see cref="ThemedToolStripRenderer"/>. "System" follows AppsUseLightTheme and UserPreferenceChanged.
/// </summary>
/// <remarks>
/// <c>Application.SetColorMode</c> is not marked experimental in the .NET 10 reference assemblies (no WFO5001
/// diagnostic is produced), so it is called directly; it is still kept behind this class so the rest of the app
/// never depends on it.
/// </remarks>
internal static class ThemeManager
{
    private static bool _subscribed;

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static Palette Current { get; private set; } = Palette.Light;
    public static bool IsDark => Current.IsDark;

    /// <summary>Raised on the UI thread after the effective palette changed.</summary>
    public static event Action? Changed;

    public static void Initialize(ThemeMode mode)
    {
        Mode = mode;
        Current = Resolve(mode) ? Palette.Dark : Palette.Light;
        SetStandardColorMode(Current.IsDark);
    }

    /// <summary>
    /// Follows the OS theme in "System" mode. Called after the first frame: the first SystemEvents subscription
    /// creates its broadcast window, which is not free.
    /// </summary>
    public static void SubscribeSystemEvents()
    {
        if (_subscribed) return;
        _subscribed = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        if (Mode == ThemeMode.System) Reevaluate(force: false); // in case the OS theme changed during startup
    }

    public static void SetMode(ThemeMode mode)
    {
        Mode = mode;
        Reevaluate(force: true);
    }

    /// <summary>True when the OS app theme is dark (HKCU\...\Personalize\AppsUseLightTheme == 0).</summary>
    public static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static bool Resolve(ThemeMode mode) => mode switch
    {
        ThemeMode.Dark => true,
        ThemeMode.Light => false,
        _ => SystemPrefersDark(),
    };

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode != ThemeMode.System) return;
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        // SystemEvents raises on its own thread or the creating thread; marshal to the UI thread.
        var form = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
        if (form is { IsHandleCreated: true, IsDisposed: false }) form.BeginInvoke(() => Reevaluate(force: false));
    }

    private static void Reevaluate(bool force)
    {
        var next = Resolve(Mode) ? Palette.Dark : Palette.Light;
        if (!force && ReferenceEquals(next, Current)) return;
        Current = next;
        SetStandardColorMode(next.IsDark);
        foreach (Form f in Application.OpenForms) ApplyToForm(f);
        Changed?.Invoke();
    }

    private static void SetStandardColorMode(bool dark)
    {
        try { Application.SetColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic); }
        catch (InvalidOperationException) { }
    }

    /// <summary>Applies palette colors to a form and its standard child controls, and themes the title bar.</summary>
    public static void ApplyToForm(Form form)
    {
        var p = Current;
        form.BackColor = p.Surface;
        form.ForeColor = p.Text;
        if (form.IsHandleCreated) ApplyTitleBar(form.Handle, p.IsDark);
        else form.HandleCreated += (_, _) => ApplyTitleBar(form.Handle, Current.IsDark);
        ApplyToChildren(form, p);
        form.Invalidate(true);
    }

    public static void ApplyToChildren(Control parent, Palette p)
    {
        foreach (Control c in parent.Controls)
        {
            switch (c)
            {
                case IThemedControl themed:
                    themed.ApplyTheme(p);
                    break;
                case ToolStrip ts:
                    ts.Renderer = new ThemedToolStripRenderer(p);
                    ts.BackColor = p.Surface;
                    ts.ForeColor = p.Text;
                    foreach (ToolStripItem item in ts.Items) ApplyToItem(item, p);
                    break;
                case TextBox or ListBox or ListView or ComboBox or NumericUpDown or TreeView:
                    c.BackColor = p.Back;
                    c.ForeColor = p.Text;
                    break;
                case Button b:
                    b.BackColor = p.Surface;
                    b.ForeColor = p.Text;
                    b.FlatStyle = p.IsDark ? FlatStyle.Flat : FlatStyle.Standard;
                    if (p.IsDark) b.FlatAppearance.BorderColor = p.Border;
                    break;
                case LinkLabel ll:
                    ll.LinkColor = p.Accent;
                    ll.ActiveLinkColor = p.Accent;
                    ll.VisitedLinkColor = p.Accent;
                    ll.ForeColor = p.Text;
                    ll.BackColor = Color.Transparent;
                    break;
                case TabPage tp:
                    tp.BackColor = p.Surface;
                    tp.ForeColor = p.Text;
                    break;
                default:
                    if (c.BackColor != Color.Transparent) c.BackColor = p.Surface;
                    c.ForeColor = p.Text;
                    break;
            }
            if (c.HasChildren && c is not IThemedControl) ApplyToChildren(c, p);
            if (c.IsHandleCreated && c is ListView or TreeView) UxTheme.SetWindowTheme(c.Handle, p.IsDark ? "DarkMode_Explorer" : "Explorer", null);
        }
    }

    private static void ApplyToItem(ToolStripItem item, Palette p)
    {
        item.ForeColor = p.Text;
        if (item is ToolStripTextBox tb)
        {
            tb.BackColor = p.Back;
            tb.ForeColor = p.Text;
        }
        if (item is ToolStripDropDownItem dd)
        {
            dd.DropDown.Renderer = new ThemedToolStripRenderer(p);
            dd.DropDown.BackColor = p.Surface;
            foreach (ToolStripItem child in dd.DropDownItems) ApplyToItem(child, p);
        }
    }

    public static unsafe void ApplyTitleBar(nint hwnd, bool dark)
    {
        int value = dark ? 1 : 0;
        _ = DwmApi.DwmSetWindowAttribute(hwnd, DwmApi.DWMWA_USE_IMMERSIVE_DARK_MODE, &value, sizeof(int));
    }

    /// <summary>Native scroll bars of custom controls follow the theme through the Explorer visual style.</summary>
    public static void ApplyScrollBarTheme(Control c)
    {
        if (c.IsHandleCreated) UxTheme.SetWindowTheme(c.Handle, Current.IsDark ? "DarkMode_Explorer" : "Explorer", null);
    }
}

/// <summary>Implemented by custom controls that paint from the palette.</summary>
internal interface IThemedControl
{
    void ApplyTheme(Palette palette);
}

/// <summary>ToolStrip renderer whose colors come from the palette.</summary>
internal sealed class ThemedToolStripRenderer : ToolStripProfessionalRenderer
{
    private readonly Palette _p;

    public ThemedToolStripRenderer(Palette p) : base(new PaletteColorTable(p))
    {
        _p = p;
        RoundedEdges = false;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? _p.Text : _p.TextDim;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Enabled == false ? _p.TextDim : _p.Text;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is ToolStripDropDown) base.OnRenderToolStripBorder(e);
        // no border line under the main tool strips
    }

    private sealed class PaletteColorTable : ProfessionalColorTable
    {
        private readonly Palette _p;
        public PaletteColorTable(Palette p) { _p = p; UseSystemColors = false; }
        public override Color ToolStripGradientBegin => _p.Surface;
        public override Color ToolStripGradientMiddle => _p.Surface;
        public override Color ToolStripGradientEnd => _p.Surface;
        public override Color ToolStripBorder => _p.Border;
        public override Color ToolStripDropDownBackground => _p.Surface;
        public override Color ImageMarginGradientBegin => _p.Surface;
        public override Color ImageMarginGradientMiddle => _p.Surface;
        public override Color ImageMarginGradientEnd => _p.Surface;
        public override Color MenuBorder => _p.Border;
        public override Color MenuItemBorder => _p.Accent;
        public override Color MenuItemSelected => _p.Hover;
        public override Color MenuItemSelectedGradientBegin => _p.Hover;
        public override Color MenuItemSelectedGradientEnd => _p.Hover;
        public override Color MenuItemPressedGradientBegin => _p.Sel;
        public override Color MenuItemPressedGradientMiddle => _p.Sel;
        public override Color MenuItemPressedGradientEnd => _p.Sel;
        public override Color ButtonSelectedHighlight => _p.Hover;
        public override Color ButtonSelectedGradientBegin => _p.Hover;
        public override Color ButtonSelectedGradientMiddle => _p.Hover;
        public override Color ButtonSelectedGradientEnd => _p.Hover;
        public override Color ButtonSelectedBorder => _p.Border;
        public override Color ButtonPressedGradientBegin => _p.Sel;
        public override Color ButtonPressedGradientMiddle => _p.Sel;
        public override Color ButtonPressedGradientEnd => _p.Sel;
        public override Color ButtonPressedBorder => _p.Accent;
        public override Color ButtonCheckedGradientBegin => _p.Sel;
        public override Color ButtonCheckedGradientMiddle => _p.Sel;
        public override Color ButtonCheckedGradientEnd => _p.Sel;
        public override Color CheckBackground => _p.Sel;
        public override Color CheckSelectedBackground => _p.Sel;
        public override Color CheckPressedBackground => _p.Sel;
        public override Color SeparatorDark => _p.Border;
        public override Color SeparatorLight => _p.Surface;
        public override Color StatusStripGradientBegin => _p.Surface;
        public override Color StatusStripGradientEnd => _p.Surface;
        public override Color GripDark => _p.Border;
        public override Color GripLight => _p.Surface;
        public override Color OverflowButtonGradientBegin => _p.Surface;
        public override Color OverflowButtonGradientMiddle => _p.Surface;
        public override Color OverflowButtonGradientEnd => _p.Surface;
    }
}
