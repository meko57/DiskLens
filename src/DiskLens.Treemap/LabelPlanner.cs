namespace DiskLens.Treemap;

/// <summary>
/// Returns the pixel width of the label text of rect <paramref name="rectIndex"/> (name, or
/// "N small items", "Free space"...), or a value &lt;= 0 for no label. Called on the planner's thread.
/// </summary>
public delegate float LabelMeasure(int rectIndex, in TmRect rect);

/// <summary>One label to draw. <c>(X, Y)</c> is the top-left of the text box (<c>Width x Height</c>).</summary>
public readonly record struct LabelPlacement(int RectIndex, float X, float Y, float Width, float Height, uint TextColor, bool IsHeader);

/// <summary>
/// Chooses which rects get a label; the UI draws the text. Header labels of expanded containers come
/// first, then tiles, each group largest first. A tile gets a label only when it is at least
/// <c>textWidth + 4</c> wide and <c>fontHeight + 2</c> tall; a header needs <c>textWidth + 4</c> and a strip
/// at least <c>fontHeight</c> tall. Text color is dark or light by the tile's luminance. At most
/// <see cref="TreemapOptions.MaxLabels"/> labels; at most 3x that many measure calls.
/// </summary>
/// <remarks>Measuring is the expensive part: the UI should cache text widths per node and font.</remarks>
public sealed class LabelPlanner
{
    private double[] _keys = new double[256];
    private int[] _items = new int[256];

    public const float Margin = 2f;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public int Plan(TreemapLayout layout, ColorMap colors, TreemapOptions options, float fontHeightPx,
        LabelMeasure measure, List<LabelPlacement> output)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(colors);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(measure);
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        int cap = options.MaxLabels;
        if (!options.ShowLabels || cap <= 0 || !(fontHeightPx > 0) || layout.IsReleased) return 0;

        float minW = fontHeightPx * 1.5f + 2 * Margin; // at least ~2 characters
        float minH = fontHeightPx + 2;
        const double HeaderBonus = 1e15; // headers sort before every tile
        ReadOnlySpan<TmRect> rects = layout.Rects;
        int n = 0;
        for (int i = 0; i < rects.Length; i++)
        {
            ref readonly TmRect r = ref rects[i];
            float w = r.W;
            if (w < minW) continue;
            double key;
            if (r.Kind == TmKind.Container)
            {
                if (r.HeaderPx < fontHeightPx) continue;
                key = -(HeaderBonus + (double)w * r.H);
            }
            else
            {
                float h = r.H;
                if (h < minH) continue;
                key = -((double)w * h);
            }
            if (n == _keys.Length)
            {
                Array.Resize(ref _keys, n * 2);
                Array.Resize(ref _items, n * 2);
            }
            _keys[n] = key;
            _items[n] = i;
            n++;
        }
        if (n == 0) return 0;
        Array.Sort(_keys, _items, 0, n);

        int measures = 0, maxMeasures = cap * 3;
        for (int k = 0; k < n && output.Count < cap && measures < maxMeasures; k++)
        {
            int i = _items[k];
            ref readonly TmRect r = ref rects[i];
            measures++;
            float tw = measure(i, in r);
            if (!(tw > 0)) continue;
            float w = r.W;
            if (tw + 2 * Margin > w) continue;
            if (r.Kind == TmKind.Container)
            {
                uint bg = colors.GetHeaderColor(r.Depth);
                float y = r.Y + 1 + (r.HeaderPx - 1 - fontHeightPx) * 0.5f; // below the 1 px separator
                output.Add(new LabelPlacement(i, r.X + Margin, y, tw, fontHeightPx, colors.GetTextColor(bg), true));
            }
            else
            {
                uint bg = colors.GetTileColor(in r);
                float x = r.X + (w - tw) * 0.5f;
                float y = r.Y + (r.H - fontHeightPx) * 0.5f;
                output.Add(new LabelPlacement(i, x, y, tw, fontHeightPx, colors.GetTextColor(bg), false));
            }
        }
        return output.Count;
    }
}
