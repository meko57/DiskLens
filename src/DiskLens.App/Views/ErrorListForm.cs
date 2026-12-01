using System.ComponentModel;
using System.Globalization;
using System.Text;
using DiskLens.App.Localization;
using DiskLens.App.Services;
using DiskLens.App.Theming;
using DiskLens.Core.Format;
using DiskLens.Core.Interop;
using DiskLens.Core.Model;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Views;

/// <summary>One scan error ready for display.</summary>
internal readonly record struct ErrorRow(string Path, string Message, string Code);

/// <summary>Virtual ListView of scan errors (Path, Error, Code) with Copy and "Restart as administrator".</summary>
internal sealed class ErrorListForm : Form
{
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        VirtualMode = true,
        FullRowSelect = true,
        HideSelection = false,
        GridLines = false,
    };
    private readonly Button _copy = new() { AutoSize = true };
    private readonly Button _restart = new() { AutoSize = true };
    private readonly Button _close = new() { AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly System.Windows.Forms.Timer _retry = new() { Interval = 50 };
    private readonly ScanSession _session;
    private readonly StoreLease? _lease;
    private ErrorRow[] _rows = [];
    private bool _loaded;

    public ErrorListForm(ScanSession session, StoreLease? lease)
    {
        _session = session;
        _lease = lease;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(860, 460);
        MinimizeBox = false;
        ShowInTaskbar = false;
        AppIcon.Apply(this);
        _list.Columns.Add("", 480);
        _list.Columns.Add("", 260);
        _list.Columns.Add("", 100);
        _list.RetrieveVirtualItem += (_, e) =>
        {
            var r = e.ItemIndex < _rows.Length ? _rows[e.ItemIndex] : new ErrorRow("", "", "");
            e.Item = new ListViewItem([r.Path, r.Message, r.Code]);
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        buttons.Controls.AddRange([_close, _restart, _copy]);
        _copy.Click += (_, _) => CopyAll();
        _restart.Click += (_, _) => { RestartRequested?.Invoke(); };
        _restart.Visible = !ElevationService.IsElevated;
        Controls.Add(_list);
        Controls.Add(buttons);
        CancelButton = _close;
        _retry.Tick += (_, _) => TryLoad();
        ApplyStrings();
        ThemeManager.ApplyToForm(this);
        Load += (_, _) => TryLoad();
    }

    /// <summary>The "Restart as administrator" button was clicked.</summary>
    public event Action? RestartRequested;

    public IReadOnlyList<ErrorRow> Rows => _rows;

    public void ApplyStrings()
    {
        Text = Title();
        _list.Columns[0].Text = Loc.T(S.ColPath);
        _list.Columns[1].Text = Loc.T(S.ColError);
        _list.Columns[2].Text = Loc.T(S.ColCode);
        _copy.Text = Loc.T(S.Copy);
        _restart.Text = Loc.T(S.TbRestartAdmin);
        _close.Text = Loc.T(S.Close);
    }

    private void TryLoad()
    {
        var errors = _session.Errors.ToArray();
        var store = _lease?.Store;
        if (store != null && _lease!.TryAddRef())
        {
            try
            {
                using var scope = ReadScope.TryEnter(store);
                if (!scope.Acquired) { _retry.Start(); return; }
                _retry.Stop();
                _rows = errors.Select(e => ToRow(store, e)).ToArray();
            }
            finally { _lease.Release(); }
        }
        else
        {
            _rows = errors.Select(e => ToRow(null, e)).ToArray();
        }
        _list.VirtualListSize = _rows.Length;
        _loaded = true;
        Text = Title();
        _list.Invalidate();
    }

    /// <summary>"Scan errors — 3 errors" once the rows are loaded (also after a language switch), else the title alone.</summary>
    private string Title() =>
        _loaded ? Loc.T(S.ErrTitle) + " — " + Loc.Plural(_rows.Length, S.ErrCount, S.ErrCountOne, SizeFormatter.FormatCount(_rows.Length, Loc.Culture)) : Loc.T(S.ErrTitle);

    public static ErrorRow ToRow(NodeStore? store, ScanError e)
    {
        string path = store != null && e.Node < store.ReadableNodeCount ? PathBuilder.GetFullPath(store, e.Node) : "#" + e.Node.ToString(CultureInfo.InvariantCulture);
        return new ErrorRow(path, Describe(e.NtStatus, e.Detail), "0x" + e.NtStatus.ToString("X8", CultureInfo.InvariantCulture));
    }

    /// <summary>NTSTATUS → Win32 error (RtlNtStatusToDosError) → system message (FormatMessage via Win32Exception).</summary>
    public static string Describe(int ntStatus, string? detail)
    {
        string msg;
        try
        {
            uint win32 = NtDll.RtlNtStatusToDosError(ntStatus);
            msg = new Win32Exception((int)win32).Message;
        }
        catch (EntryPointNotFoundException)
        {
            msg = "";
        }
        if (!string.IsNullOrWhiteSpace(detail) && !string.Equals(detail, msg, StringComparison.Ordinal))
            msg = msg.Length == 0 ? detail : msg + " — " + detail;
        return msg;
    }

    private void CopyAll()
    {
        var sb = new StringBuilder();
        sb.Append(Loc.T(S.ColPath)).Append('\t').Append(Loc.T(S.ColError)).Append('\t').Append(Loc.T(S.ColCode)).AppendLine();
        foreach (var r in _rows) sb.Append(r.Path).Append('\t').Append(r.Message).Append('\t').Append(r.Code).AppendLine();
        try { Clipboard.SetText(sb.ToString()); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _retry.Dispose();
        base.Dispose(disposing);
    }
}
