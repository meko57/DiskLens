using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static DiskLens.Setup.Ui.TaskDialogNative;

namespace DiskLens.Setup.Ui;

/// <summary>One page of the task dialog (what TASKDIALOGCONFIG describes, plus managed handlers).</summary>
internal sealed class TaskDialogPage
{
    public string Title { get; init; } = "";
    public string MainInstruction { get; init; } = "";
    public string Content { get; init; } = "";
    public string? Footer { get; init; }
    public nint Icon { get; init; }
    public IReadOnlyList<(int Id, string Text)> Buttons { get; init; } = [];
    public int DefaultButton { get; init; }
    public string? VerificationText { get; init; }
    public bool VerificationChecked { get; init; }
    public bool ProgressBar { get; init; }
    public bool Timer { get; init; }

    /// <summary>Client width in dialog units; wide enough that typical install paths are not ellipsized.</summary>
    public uint Width { get; init; } = 280;

    /// <summary>Return true to close the dialog with this button, false to keep it open.</summary>
    public Func<TaskDialogHost, int, bool>? ButtonClicked { get; init; }

    /// <summary>After the page was created or navigated to.</summary>
    public Action<TaskDialogHost>? Shown { get; init; }

    /// <summary>About every 200 ms when <see cref="Timer"/> is set.</summary>
    public Action<TaskDialogHost>? Tick { get; init; }
}

/// <summary>
/// Runs one <c>TaskDialogIndirect</c> window and navigates it between pages (TDM_NAVIGATE_PAGE). All strings and
/// configs live in native memory owned by the host until the dialog has closed. The native callback is an
/// <see cref="UnmanagedCallersOnlyAttribute"/> function pointer that finds the host through a GCHandle.
/// </summary>
internal sealed unsafe class TaskDialogHost : IDisposable
{
    private readonly List<nint> _allocations = [];
    private GCHandle _self;
    private TaskDialogPage _page = new();

    public nint Hwnd { get; private set; }
    public bool VerificationChecked { get; private set; }
    public TaskDialogPage CurrentPage => _page;

    /// <summary>First exception thrown by a page handler (the dialog is closed when that happens).</summary>
    public Exception? HandlerError { get; private set; }

    /// <summary>Shows the dialog; returns the button that closed it.</summary>
    public int Show(TaskDialogPage first)
    {
        _self = GCHandle.Alloc(this);
        try
        {
            _page = first;
            VerificationChecked = first.VerificationChecked;
            TASKDIALOGCONFIG* cfg = Build(first);
            int button = 0, radio = 0, verification = 0;
            int hr = TaskDialogIndirect(cfg, &button, &radio, &verification);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            Hwnd = 0;
            return button;
        }
        finally
        {
            _self.Free();
        }
    }

    public void Navigate(TaskDialogPage page)
    {
        _page = page;
        VerificationChecked = page.VerificationChecked;
        SendMessage(Hwnd, TDM_NAVIGATE_PAGE, 0, (nint)Build(page));
    }

    public void SetProgressRange(int max) => SendMessage(Hwnd, TDM_SET_PROGRESS_BAR_RANGE, 0, (nint)(max << 16));

    public void SetProgress(int value) => SendMessage(Hwnd, TDM_SET_PROGRESS_BAR_POS, (nuint)value, 0);

    public void SetContent(string text) => SendMessage(Hwnd, TDM_SET_ELEMENT_TEXT, TDE_CONTENT, (nint)Str(text));

    public void EnableButton(int id, bool enabled) => SendMessage(Hwnd, TDM_ENABLE_BUTTON, (nuint)id, enabled ? 1 : 0);

    /// <summary>Simulates a button click (closes the dialog when the page's handler says so).</summary>
    public void ClickButton(int id) => SendMessage(Hwnd, TDM_CLICK_BUTTON, (nuint)id, 0);

    private TASKDIALOGCONFIG* Build(TaskDialogPage p)
    {
        var cfg = (TASKDIALOGCONFIG*)Alloc(sizeof(TASKDIALOGCONFIG));
        *cfg = default;
        cfg->cbSize = (uint)sizeof(TASKDIALOGCONFIG);
        uint flags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_CAN_BE_MINIMIZED;
        if (p.ProgressBar) flags |= TDF_SHOW_PROGRESS_BAR;
        if (p.Timer) flags |= TDF_CALLBACK_TIMER;
        if (p.VerificationChecked) flags |= TDF_VERIFICATION_FLAG_CHECKED;
        cfg->dwFlags = flags;
        cfg->pszWindowTitle = Str(p.Title);
        cfg->hMainIcon = p.Icon;
        cfg->pszMainInstruction = Str(p.MainInstruction);
        cfg->pszContent = Str(p.Content);
        cfg->pszFooter = p.Footer == null ? null : Str(p.Footer);
        cfg->pszVerificationText = p.VerificationText == null ? null : Str(p.VerificationText);
        if (p.Buttons.Count > 0)
        {
            var buttons = (TASKDIALOG_BUTTON*)Alloc(sizeof(TASKDIALOG_BUTTON) * p.Buttons.Count);
            for (int i = 0; i < p.Buttons.Count; i++)
            {
                buttons[i].nButtonID = p.Buttons[i].Id;
                buttons[i].pszButtonText = Str(p.Buttons[i].Text);
            }
            cfg->cButtons = (uint)p.Buttons.Count;
            cfg->pButtons = buttons;
        }
        cfg->nDefaultButton = p.DefaultButton;
        cfg->cxWidth = p.Width;
        cfg->pfCallback = &Callback;
        cfg->lpCallbackData = GCHandle.ToIntPtr(_self);
        return cfg;
    }

    [UnmanagedCallersOnly]
    private static int Callback(nint hwnd, uint msg, nuint wParam, nint lParam, nint refData)
    {
        if (refData == 0) return S_OK;
        var host = (TaskDialogHost)GCHandle.FromIntPtr(refData).Target!;
        try
        {
            return host.Handle(hwnd, msg, wParam);
        }
        catch (Exception ex)
        {
            host.HandlerError ??= ex;
            // Close the dialog: the caller reports the error.
            if (msg != TDN_DESTROYED && hwnd != 0) PostMessage(hwnd, 0x0010 /* WM_CLOSE */, 0, 0);
            return S_OK;
        }
    }

    private int Handle(nint hwnd, uint msg, nuint wParam)
    {
        switch (msg)
        {
            case TDN_CREATED:
                Hwnd = hwnd;
                SetWindowIcons(hwnd);
                _page.Shown?.Invoke(this);
                return S_OK;
            case TDN_NAVIGATED:
                Hwnd = hwnd;
                _page.Shown?.Invoke(this);
                return S_OK;
            case TDN_BUTTON_CLICKED:
                if (HandlerError != null) return S_OK;
                var handler = _page.ButtonClicked;
                return handler == null || handler(this, (int)wParam) ? S_OK : S_FALSE;
            case TDN_TIMER:
                _page.Tick?.Invoke(this);
                return S_OK;
            case TDN_VERIFICATION_CLICKED:
                VerificationChecked = wParam != 0;
                return S_OK;
            case TDN_DESTROYED:
                Hwnd = 0;
                return S_OK;
            default:
                return S_OK;
        }
    }

    /// <summary>Title-bar and taskbar icon = the exe's own icon (the DiskLens logo). Best effort: no icon is not an error.</summary>
    private static void SetWindowIcons(nint hwnd)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        nint large = 0, small = 0;
        fixed (char* p = exe)
        {
            if (ExtractIconEx(p, 0, &large, &small, 1) == 0) return;
        }
        // The window keeps these icons for its lifetime; the process ends with the dialog, so they are not destroyed.
        if (small != 0) SendMessage(hwnd, WM_SETICON, ICON_SMALL, small);
        if (large != 0) SendMessage(hwnd, WM_SETICON, ICON_BIG, large);
    }

    private char* Str(string s)
    {
        nint p = Marshal.StringToHGlobalUni(s);
        _allocations.Add(p);
        return (char*)p;
    }

    private nint Alloc(int bytes)
    {
        nint p = Marshal.AllocHGlobal(bytes);
        _allocations.Add(p);
        return p;
    }

    public void Dispose()
    {
        foreach (nint p in _allocations) Marshal.FreeHGlobal(p);
        _allocations.Clear();
    }
}
