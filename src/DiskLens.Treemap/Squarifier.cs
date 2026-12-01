using System.Runtime.CompilerServices;

namespace DiskLens.Treemap;

/// <summary>Edges of one squarified tile.</summary>
internal struct RectF
{
    public float X0;
    public float Y0;
    public float X1;
    public float Y1;
}

/// <summary>
/// Squarified treemap row layout (Bruls, Huizing, van Wijk 2000). Areas are laid out in the given
/// order (callers pass them descending, with the SmallItems tile last). The row is grown while the
/// worst aspect ratio does not get worse; each finished row is placed along the shorter side.
/// </summary>
/// <remarks>
/// Exactness: every shared edge is computed once and written to both neighbours, the last row ends
/// exactly at the far edge and the last tile of each row ends exactly at the row end, so the output
/// tiles the input rect with bit-identical shared float edges (no cracks after pixel snapping).
/// </remarks>
internal static class Squarifier
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Layout(ReadOnlySpan<double> areas, double x0, double y0, double x1, double y1, Span<RectF> dst)
    {
        int n = areas.Length;
        if (dst.Length < n) throw new ArgumentException("Destination is smaller than the area list.", nameof(dst));
        float fx1 = (float)x1, fy1 = (float)y1;
        int i = 0;
        while (i < n)
        {
            double rw = x1 - x0, rh = y1 - y0;
            if (!(rw > 0) || !(rh > 0))
            {
                // Degenerate remainder (numeric noise): emit empty tiles at the corner.
                float fx = (float)Math.Min(x0, x1), fy = (float)Math.Min(y0, y1);
                for (; i < n; i++) dst[i] = new RectF { X0 = fx, Y0 = fy, X1 = fx, Y1 = fy };
                return;
            }

            bool vertical = rw >= rh; // the row becomes a column along the left edge
            double side = vertical ? rh : rw;
            double s2 = side * side;
            double sum = areas[i], amin = sum, amax = sum;
            double worst = Worst(sum, amin, amax, s2);
            int j = i + 1;
            while (j < n)
            {
                double a = areas[j];
                double ns = sum + a;
                double nmin = a < amin ? a : amin;
                double nmax = a > amax ? a : amax;
                double nw = Worst(ns, nmin, nmax, s2);
                if (nw > worst) break;
                sum = ns;
                amin = nmin;
                amax = nmax;
                worst = nw;
                j++;
            }

            bool lastRow = j == n;
            double t = sum / side; // row thickness
            if (vertical)
            {
                double xe = lastRow ? x1 : Math.Min(x0 + t, x1);
                float fa = (float)x0, fb = lastRow ? fx1 : (float)xe;
                float prev = (float)y0;
                double cum = 0;
                for (int k = i; k < j; k++)
                {
                    cum += areas[k];
                    float next = k == j - 1 ? fy1 : (float)Math.Min(y0 + cum / t, y1);
                    dst[k] = new RectF { X0 = fa, Y0 = prev, X1 = fb, Y1 = next };
                    prev = next;
                }
                x0 = xe;
            }
            else
            {
                double ye = lastRow ? y1 : Math.Min(y0 + t, y1);
                float fa = (float)y0, fb = lastRow ? fy1 : (float)ye;
                float prev = (float)x0;
                double cum = 0;
                for (int k = i; k < j; k++)
                {
                    cum += areas[k];
                    float next = k == j - 1 ? fx1 : (float)Math.Min(x0 + cum / t, x1);
                    dst[k] = new RectF { X0 = prev, Y0 = fa, X1 = next, Y1 = fb };
                    prev = next;
                }
                y0 = ye;
            }
            i = j;
        }
    }

    /// <summary>Worst aspect ratio of a row with total area <paramref name="sum"/> along a side of length sqrt(s2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Worst(double sum, double amin, double amax, double s2)
    {
        double ss = sum * sum;
        double a = s2 * amax / ss;
        double b = ss / (s2 * amin);
        return a > b ? a : b;
    }
}
