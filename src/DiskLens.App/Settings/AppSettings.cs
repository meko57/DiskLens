using System.Text.Json.Serialization;
using DiskLens.Core.Format;
using DiskLens.Core.Scanning;

namespace DiskLens.App.Settings;

internal enum ThemeMode { System = 0, Light = 1, Dark = 2 }

/// <summary>What the bars, the % column, the default sort and the treemap weight use.</summary>
internal enum ViewMode { Size = 0, Allocated = 1, FileCount = 2, Percent = 3 }

internal enum TreemapPosition { Right = 0, Bottom = 1 }

internal enum TreemapShading { Cushion = 0, Flat = 1 }

internal enum TreemapLayoutKind { Nested = 0, LeavesOnly = 1 }

/// <summary>Persisted state of one tree column.</summary>
internal sealed record ColumnSetting
{
    public string Id { get; set; } = "";
    /// <summary>Width in logical pixels (96 DPI).</summary>
    public int Width { get; set; }
    public bool Visible { get; set; } = true;
    public int Order { get; set; }
}

internal sealed record WindowBounds
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>
/// Everything DiskLens persists (plan §6). Serialized by <see cref="SettingsJsonContext"/> to
/// <c>%APPDATA%\DiskLens\settings.json</c>.
/// </summary>
internal sealed record AppSettings
{
    public const int MaxRecentPaths = 10;

    public int SchemaVersion { get; set; } = 1;

    // ---- general ---------------------------------------------------------------------------
    /// <summary>A language code from <c>Loc.Languages</c> ("tr", "en", "es", ...), or null (= follow the Windows display language).</summary>
    public string? Language { get; set; }
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public bool ExplorerContextMenu { get; set; }
    public bool AlwaysElevated { get; set; }
    public bool SingleInstance { get; set; } = true;

    // ---- window ----------------------------------------------------------------------------
    public WindowBounds? Window { get; set; }
    /// <summary>Tree pane share of the main split (0..1).</summary>
    public double TreeSplitRatio { get; set; } = 0.5;
    /// <summary>Treemap share of the right pane (0..1); the rest is the File Types / Largest Files strip.</summary>
    public double TreemapSplitRatio { get; set; } = 0.62;
    public TreemapPosition TreemapPosition { get; set; } = TreemapPosition.Right;
    /// <summary>0 = File Types, 1 = Largest Files.</summary>
    public int BottomTab { get; set; }

    // ---- tree ------------------------------------------------------------------------------
    public List<ColumnSetting> Columns { get; set; } = [];
    public string SortColumn { get; set; } = "Size";
    public bool SortDescending { get; set; } = true;
    public ViewMode Mode { get; set; } = ViewMode.Size;
    public SizeUnit Unit { get; set; } = SizeUnit.Auto;
    public int Decimals { get; set; } = 1;
    public bool FilesInTree { get; set; }
    public bool ShowSizeBars { get; set; } = true;
    public bool BoldLargeItems { get; set; } = true;
    public bool CompressedInBlue { get; set; } = true;

    // ---- scanning --------------------------------------------------------------------------
    public ScanEngineKind Engine { get; set; } = ScanEngineKind.Auto;
    public int Threads { get; set; }
    public bool SkipUnpopulatedCloudDirs { get; set; } = true;
    public bool CountHardLinksOnce { get; set; } = true;
    public bool ShowNtfsMetadata { get; set; }
    public bool IncludeDirIndexAllocation { get; set; }
    public bool LiveUpdates { get; set; } = true;

    // ---- treemap ---------------------------------------------------------------------------
    public TreemapShading TreemapShading { get; set; } = TreemapShading.Cushion;
    public TreemapLayoutKind TreemapLayout { get; set; } = TreemapLayoutKind.Nested;
    public bool TreemapHeaders { get; set; } = true;
    public bool TreemapLabels { get; set; } = true;
    public bool TreemapLegend { get; set; } = true;
    public bool TreemapFreeSpace { get; set; } = true;
    public int TreemapMinTilePx { get; set; } = 3;

    // ---- misc ------------------------------------------------------------------------------
    public List<string> RecentPaths { get; set; } = [];
    public bool AdminHintDismissed { get; set; }
    public int TopN { get; set; } = 1000;

    /// <summary>Deep copy (JSON round trip) so dialogs can edit without touching the live instance.</summary>
    public AppSettings DeepCopy() =>
        System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings),
            SettingsJsonContext.Default.AppSettings) ?? new AppSettings();

    /// <summary>Moves <paramref name="path"/> to the front of the recent list (case-insensitive, max 10).</summary>
    public void AddRecentPath(string path)
    {
        RecentPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentPaths.Insert(0, path);
        if (RecentPaths.Count > MaxRecentPaths) RecentPaths.RemoveRange(MaxRecentPaths, RecentPaths.Count - MaxRecentPaths);
    }

    /// <summary>Clamps values that came from disk into their valid ranges.</summary>
    public void Sanitize()
    {
        Decimals = Math.Clamp(Decimals, 0, 3);
        Threads = Math.Clamp(Threads, 0, 64);
        TopN = Math.Clamp(TopN, 10, 100_000);
        TreemapMinTilePx = Math.Clamp(TreemapMinTilePx, 1, 32);
        TreeSplitRatio = double.IsFinite(TreeSplitRatio) ? Math.Clamp(TreeSplitRatio, 0.1, 0.9) : 0.5;
        TreemapSplitRatio = double.IsFinite(TreemapSplitRatio) ? Math.Clamp(TreemapSplitRatio, 0.1, 0.9) : 0.62;
        BottomTab = Math.Clamp(BottomTab, 0, 1);
        Columns ??= [];
        // A hand-edited file can contain [null] / {"Id": null}: the main window applies these before its message
        // loop runs, where an exception is fatal.
        Columns.RemoveAll(c => c is null || string.IsNullOrEmpty(c.Id));
        RecentPaths ??= [];
        RecentPaths.RemoveAll(string.IsNullOrWhiteSpace);
        if (RecentPaths.Count > MaxRecentPaths) RecentPaths.RemoveRange(MaxRecentPaths, RecentPaths.Count - MaxRecentPaths);
        SortColumn ??= "Size";
        // The string-enum converter also accepts integers, so out-of-range values reach here. The Options dialog
        // uses these as combo indices (an undefined value would throw there).
        if (!Enum.IsDefined(Theme)) Theme = ThemeMode.System;
        if (!Enum.IsDefined(Mode)) Mode = ViewMode.Size;
        if (!Enum.IsDefined(Unit)) Unit = SizeUnit.Auto;
        if (!Enum.IsDefined(Engine)) Engine = ScanEngineKind.Auto;
        if (!Enum.IsDefined(TreemapPosition)) TreemapPosition = TreemapPosition.Right;
        if (!Enum.IsDefined(TreemapShading)) TreemapShading = TreemapShading.Cushion;
        if (!Enum.IsDefined(TreemapLayout)) TreemapLayout = TreemapLayoutKind.Nested;
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    UseStringEnumConverter = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
