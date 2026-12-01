using DiskLens.App.Settings;
using DiskLens.Core.Format;

namespace DiskLens.App.Services;

/// <summary>Display state shared by the tree, the stats views and the (future) treemap.</summary>
internal sealed class ViewOptions
{
    public ViewMode Mode { get; private set; } = ViewMode.Size;
    public SizeUnit Unit { get; private set; } = SizeUnit.Auto;
    public int Decimals { get; private set; } = 1;
    public bool FilesInTree { get; private set; }
    public bool ShowSizeBars { get; private set; } = true;
    public bool BoldLargeItems { get; private set; } = true;
    public bool CompressedInBlue { get; private set; } = true;

    /// <summary>Raised after any value changed. The bool is true when only formatting changed (no re-sort needed).</summary>
    public event Action<bool>? Changed;

    public void LoadFrom(AppSettings s)
    {
        Mode = s.Mode;
        Unit = s.Unit;
        Decimals = Math.Clamp(s.Decimals, 0, 3);
        FilesInTree = s.FilesInTree;
        ShowSizeBars = s.ShowSizeBars;
        BoldLargeItems = s.BoldLargeItems;
        CompressedInBlue = s.CompressedInBlue;
        Changed?.Invoke(false);
    }

    public void SaveTo(AppSettings s)
    {
        s.Mode = Mode;
        s.Unit = Unit;
        s.Decimals = Decimals;
        s.FilesInTree = FilesInTree;
        s.ShowSizeBars = ShowSizeBars;
        s.BoldLargeItems = BoldLargeItems;
        s.CompressedInBlue = CompressedInBlue;
    }

    public void SetMode(ViewMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        Changed?.Invoke(false);
    }

    public void SetUnit(SizeUnit unit)
    {
        if (Unit == unit) return;
        Unit = unit;
        Changed?.Invoke(true);
    }

    public void SetDecimals(int decimals)
    {
        decimals = Math.Clamp(decimals, 0, 3);
        if (Decimals == decimals) return;
        Decimals = decimals;
        Changed?.Invoke(true);
    }

    public void SetFilesInTree(bool value)
    {
        if (FilesInTree == value) return;
        FilesInTree = value;
        Changed?.Invoke(false);
    }

    public string FormatSize(long bytes) => SizeFormatter.Format(bytes, Unit, Decimals, Localization.Loc.Culture);
}
