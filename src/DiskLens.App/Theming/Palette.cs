namespace DiskLens.App.Theming;

/// <summary>Colors used by every custom-painted control. Two variants: <see cref="Light"/> and <see cref="Dark"/>.</summary>
internal sealed record Palette
{
    public required bool IsDark { get; init; }
    public required Color Back { get; init; }
    public required Color Surface { get; init; }
    public required Color Text { get; init; }
    public required Color TextDim { get; init; }
    public required Color Accent { get; init; }
    public required Color Sel { get; init; }
    public required Color SelText { get; init; }
    public required Color SelInactive { get; init; }
    public required Color Hover { get; init; }
    public required Color Grid { get; init; }
    public required Color Header { get; init; }
    public required Color HeaderText { get; init; }
    public required Color Border { get; init; }
    public required Color BarFrom { get; init; }
    public required Color BarTo { get; init; }
    public required Color Compressed { get; init; }
    public required Color Secondary { get; init; }
    public required Color InfoBack { get; init; }
    public required Color InfoText { get; init; }
    public required Color Error { get; init; }
    public required Color Focus { get; init; }

    public static readonly Palette Light = new()
    {
        IsDark = false,
        Back = Color.FromArgb(0xFF, 0xFF, 0xFF),
        Surface = Color.FromArgb(0xF3, 0xF3, 0xF3),
        Text = Color.FromArgb(0x1B, 0x1B, 0x1B),
        TextDim = Color.FromArgb(0x6B, 0x6B, 0x6B),
        Accent = Color.FromArgb(0x00, 0x67, 0xC0),
        Sel = Color.FromArgb(0xCC, 0xE4, 0xF7),
        SelText = Color.FromArgb(0x1B, 0x1B, 0x1B),
        SelInactive = Color.FromArgb(0xE5, 0xE5, 0xE5),
        Hover = Color.FromArgb(0xEE, 0xF5, 0xFC),
        Grid = Color.FromArgb(0xEC, 0xEC, 0xEC),
        Header = Color.FromArgb(0xF7, 0xF7, 0xF7),
        HeaderText = Color.FromArgb(0x33, 0x33, 0x33),
        Border = Color.FromArgb(0xD6, 0xD6, 0xD6),
        BarFrom = Color.FromArgb(0xB7, 0xD7, 0xF6),
        BarTo = Color.FromArgb(0x5B, 0xA0, 0xE6),
        Compressed = Color.FromArgb(0x00, 0x4E, 0xC2),
        Secondary = Color.FromArgb(0x8A, 0x8A, 0x8A),
        InfoBack = Color.FromArgb(0xFF, 0xF4, 0xCE),
        InfoText = Color.FromArgb(0x3B, 0x2E, 0x00),
        Error = Color.FromArgb(0xC4, 0x2B, 0x1C),
        Focus = Color.FromArgb(0x00, 0x67, 0xC0),
    };

    public static readonly Palette Dark = new()
    {
        IsDark = true,
        Back = Color.FromArgb(0x1F, 0x1F, 0x1F),
        Surface = Color.FromArgb(0x2B, 0x2B, 0x2B),
        Text = Color.FromArgb(0xED, 0xED, 0xED),
        TextDim = Color.FromArgb(0xA0, 0xA0, 0xA0),
        Accent = Color.FromArgb(0x4C, 0xC2, 0xFF),
        Sel = Color.FromArgb(0x0F, 0x4A, 0x75),
        SelText = Color.FromArgb(0xFF, 0xFF, 0xFF),
        SelInactive = Color.FromArgb(0x3A, 0x3A, 0x3A),
        Hover = Color.FromArgb(0x2D, 0x36, 0x40),
        Grid = Color.FromArgb(0x30, 0x30, 0x30),
        Header = Color.FromArgb(0x26, 0x26, 0x26),
        HeaderText = Color.FromArgb(0xD0, 0xD0, 0xD0),
        Border = Color.FromArgb(0x3C, 0x3C, 0x3C),
        BarFrom = Color.FromArgb(0x23, 0x4B, 0x6E),
        BarTo = Color.FromArgb(0x3D, 0x8F, 0xE0),
        Compressed = Color.FromArgb(0x6C, 0xB8, 0xFF),
        Secondary = Color.FromArgb(0x8A, 0x8A, 0x8A),
        InfoBack = Color.FromArgb(0x43, 0x35, 0x19),
        InfoText = Color.FromArgb(0xF5, 0xE6, 0xB8),
        Error = Color.FromArgb(0xFF, 0x99, 0xA4),
        Focus = Color.FromArgb(0x4C, 0xC2, 0xFF),
    };
}
