using System.Runtime.CompilerServices;
using AiPhoto.Core.Imaging;

namespace AiPhoto.Core.Snapping;

/// <summary>
/// Pure C# computer-vision detector that finds visual boxes (buttons, inputs, cards, images, panels, including
/// modern rounded-corner controls) and full text lines / paragraphs around a cursor point directly from the
/// frozen <see cref="Bgra32Image"/> screenshot.
/// <para>
/// Uses a per-screenshot precomputed <see cref="EdgeSnapContext"/> with 1D/2D integral prefix tables so edge
/// continuity queries run in <c>O(1)</c> time per edge instead of rescanning pixels on every mouse move.
/// </para>
/// </summary>
public static class EdgeRectDetector
{
    private const int MaxBoxSearchRadiusX = 720;
    private const int MaxBoxSearchRadiusY = 480;
    private const int MaxTextSearchRadiusX = 1600;
    private const int MaxTextSearchRadiusY = 360;

    // Base logical-pixel thresholds (at 100% DPI); scaled by monitor DPI at query time so 2K/4K displays
    // keep block/panel-level snapping (>= ~120x60 logical px) instead of snapping to tiny buttons or single text lines.
    private const int MinBoxWidth = SnapIndex.MinChildWidth;
    private const int MinBoxHeight = SnapIndex.MinChildHeight;
    private const int MinBoxArea = SnapIndex.MinChildArea;
    private const int MinTextBlockWidth = SnapIndex.MinTextWidth;
    private const int MinTextBlockHeight = SnapIndex.MinTextHeight;

    private static readonly ConditionalWeakTable<Bgra32Image, EdgeSnapContext> ContextCache = new();

    /// <summary>
    /// Precomputes the integral edge and stroke tables for <paramref name="image"/> so subsequent hover queries are instantaneous.
    /// </summary>
    public static void Prewarm(Bgra32Image image)
    {
        ArgumentNullException.ThrowIfNull(image);
        _ = GetOrCreateContext(image);
    }

    private static EdgeSnapContext GetOrCreateContext(Bgra32Image image)
        => ContextCache.GetValue(image, static img => new EdgeSnapContext(img));

    /// <summary>
    /// Detects snappable multi-line text blocks and block/panel-sized visual boxes containing <c>(x, y)</c>
    /// within <paramref name="clipBounds"/>, scaled for <paramref name="dpiScale"/>.
    /// </summary>
    public static IReadOnlyList<SnapCandidate> DetectAroundPoint(
        Bgra32Image image,
        int x,
        int y,
        PixelRect clipBounds,
        double dpiScale = 1.0)
    {
        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        var minW = (int)Math.Round(MinBoxWidth * scale);
        var minH = (int)Math.Round(MinBoxHeight * scale);
        var bounds = clipBounds.IsEmpty ? image.Bounds : clipBounds.Intersect(image.Bounds);
        if (!bounds.Contains(x, y) || bounds.Width < minW || bounds.Height < minH) return [];

        var ctx = GetOrCreateContext(image);
        var results = new List<SnapCandidate>(6);

        var radiusScale = Math.Min(scale, 2.0);
        var textRadX = (int)Math.Round(MaxTextSearchRadiusX * radiusScale);
        var textRadY = (int)Math.Round(MaxTextSearchRadiusY * radiusScale);
        var textRoi = PixelRect.FromLTRB(
            Math.Max(bounds.X, x - textRadX),
            Math.Max(bounds.Y, y - textRadY),
            Math.Min(bounds.Right, x + textRadX),
            Math.Min(bounds.Bottom, y + textRadY));

        var detectedTextRect = DetectTextRegions(ctx, x, y, textRoi, scale, results);

        var boxRadX = (int)Math.Round(MaxBoxSearchRadiusX * radiusScale);
        var boxRadY = (int)Math.Round(MaxBoxSearchRadiusY * radiusScale);
        var boxRoi = PixelRect.FromLTRB(
            Math.Max(bounds.X, x - boxRadX),
            Math.Max(bounds.Y, y - boxRadY),
            Math.Min(bounds.Right, x + boxRadX),
            Math.Min(bounds.Bottom, y + boxRadY));

        DetectVisualBoxes(ctx, x, y, boxRoi, detectedTextRect, scale, results);

        return results;
    }

    // ------------------------------------------------------------------ precomputed integral context

    private sealed class EdgeSnapContext
    {
        public readonly Bgra32Image Image;
        public readonly int Width;
        public readonly int Height;

        /// <summary>
        /// Row-wise prefix sums of horizontal boundary pixels: <c>HorizEdgeRowPrefix[y * (Width + 1) + x]</c>.
        /// Allows <c>O(1)</c> exact evaluation of horizontal edge continuity over any segment <c>[x0, x1]</c>.
        /// </summary>
        public readonly int[] HorizEdgeRowPrefix;

        /// <summary>
        /// Column-wise prefix sums of vertical boundary pixels: <c>VertEdgeColPrefix[x * (Height + 1) + y]</c>.
        /// Allows <c>O(1)</c> exact evaluation of vertical edge continuity over any segment <c>[y0, y1]</c>.
        /// </summary>
        public readonly int[] VertEdgeColPrefix;

        /// <summary>
        /// Row-wise prefix sums of high-contrast glyph stroke transitions: <c>StrokeRowPrefix[y * (Width + 1) + x]</c>.
        /// Allows <c>O(1)</c> row activity queries across any horizontal band <c>[x0, x1]</c>.
        /// </summary>
        public readonly int[] StrokeRowPrefix;

        public EdgeSnapContext(Bgra32Image image)
        {
            Image = image;
            Width = image.Width;
            Height = image.Height;

            var w = Width;
            var h = Height;
            var stride = image.Stride;
            var pixels = image.Pixels;

            HorizEdgeRowPrefix = new int[h * (w + 1)];
            VertEdgeColPrefix = new int[w * (h + 1)];
            StrokeRowPrefix = new int[h * (w + 1)];

            if (w < 4 || h < 4) return;

            for (var y = 1; y < h - 1; y++)
            {
                var rowAbove = (y - 1) * stride;
                var rowAt = y * stride;
                var rowBelow = (y + 1) * stride;
                var hBase = y * (w + 1);
                var sBase = y * (w + 1);
                var hSum = 0;
                var sSum = 0;

                for (var x = 0; x < w; x++)
                {
                    if (x >= 2 && x < w - 2)
                    {
                        if (IsHorizontalStrokeEdge(pixels, rowAt, x))
                        {
                            sSum++;
                        }
                    }

                    if (x >= 1 && x < w - 1)
                    {
                        var px4 = x * 4;
                        var g1 = ColorDistSq(pixels, rowAt + px4, rowAbove + px4);
                        var g2 = ColorDistSq(pixels, rowBelow + px4, rowAbove + px4);
                        var tanAbove = ColorDistSq(pixels, rowAbove + px4 + 4, rowAbove + px4 - 4);
                        var tanAt = ColorDistSq(pixels, rowAt + px4 + 4, rowAt + px4 - 4);
                        if ((g1 >= 169 || g2 >= 225) && (tanAbove <= 441 || tanAt <= 441))
                        {
                            hSum++;
                        }

                        var v1 = ColorDistSq(pixels, rowAt + px4, rowAt + px4 - 4);
                        var v2 = ColorDistSq(pixels, rowAt + px4 + 4, rowAt + px4 - 4);
                        var tanLeft = ColorDistSq(pixels, rowBelow + px4 - 4, rowAbove + px4 - 4);
                        var tanColAt = ColorDistSq(pixels, rowBelow + px4, rowAbove + px4);
                        var isVertEdge = (v1 >= 169 || v2 >= 225) && (tanLeft <= 441 || tanColAt <= 441) ? 1 : 0;
                        var vBase = x * (h + 1);
                        VertEdgeColPrefix[vBase + y + 1] = VertEdgeColPrefix[vBase + y] + isVertEdge;
                    }

                    HorizEdgeRowPrefix[hBase + x + 1] = hSum;
                    StrokeRowPrefix[sBase + x + 1] = sSum;
                }
            }

            // Fill final y = h - 1 entry for vertical prefix sums.
            for (var x = 1; x < w - 1; x++)
            {
                var vBase = x * (h + 1);
                VertEdgeColPrefix[vBase + h] = VertEdgeColPrefix[vBase + h - 1];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CountRowStrokes(int y, int x0, int x1)
        {
            if (y <= 0 || y >= Height - 1 || x1 <= x0) return 0;
            var rowBase = y * (Width + 1);
            return StrokeRowPrefix[rowBase + x1] - StrokeRowPrefix[rowBase + x0];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CountHorizEdgeHits(int y, int x0, int x1)
        {
            if (y <= 0 || y >= Height - 1 || x1 <= x0) return 0;
            var rowBase = y * (Width + 1);
            return HorizEdgeRowPrefix[rowBase + x1] - HorizEdgeRowPrefix[rowBase + x0];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CountVertEdgeHits(int x, int y0, int y1)
        {
            if (x <= 0 || x >= Width - 1 || y1 <= y0) return 0;
            var colBase = x * (Height + 1);
            return VertEdgeColPrefix[colBase + y1] - VertEdgeColPrefix[colBase + y0];
        }
    }

    // ------------------------------------------------------------------ text line & paragraph detection

    /// <summary>
    /// Detects a multi-line text block / paragraph at <c>(x, y)</c> using <c>O(1)</c> integral stroke queries,
    /// two-pass full-width stabilization, and column-overlap validation so multi-column layouts never merge across gutters.
    /// Standalone single text lines are intentionally not emitted to keep snapping at block/panel granularity.
    /// </summary>
    private static PixelRect DetectTextRegions(EdgeSnapContext ctx, int x, int y, PixelRect roi, double scale, List<SnapCandidate> results)
    {
        var image = ctx.Image;
        var rx0 = roi.X;
        var rx1 = roi.Right;
        var ry0 = roi.Y;
        var ry1 = roi.Bottom;
        var w = rx1 - rx0;
        var h = ry1 - ry0;

        var minTextWidth = (int)Math.Round(MinTextBlockWidth * scale);
        var minTextHeight = (int)Math.Round(MinTextBlockHeight * scale);
        var minTextArea = (long)Math.Round(MinBoxArea * scale * scale);
        if (w < minTextWidth || h < minTextHeight) return default;

        // Check if (x, y) is near glyph strokes in O(height) via prefix sums.
        var nearY = (int)Math.Round(16 * scale);
        var nearX = (int)Math.Round(32 * scale);
        var nearTransitions = 0;
        var ny0 = Math.Max(ry0, y - nearY);
        var ny1 = Math.Min(ry1 - 1, y + nearY);
        var nx0 = Math.Max(rx0 + 2, x - nearX);
        var nx1 = Math.Min(rx1 - 2, x + nearX);
        for (var py = ny0; py <= ny1; py++)
        {
            nearTransitions += ctx.CountRowStrokes(py, nx0, nx1);
        }
        if (nearTransitions < 20) return default;

        // Pass 1: Find initial vertical bounds [lineTop, lineBottom] around (x, y) using a local window.
        var initHalfBand = (int)Math.Round(140 * scale);
        var initBandX0 = Math.Max(rx0 + 2, x - initHalfBand);
        var initBandX1 = Math.Min(rx1 - 2, x + initHalfBand);
        Span<bool> rowActive = h <= 2048 ? stackalloc bool[h] : new bool[h];
        ComputeRowActivity(ctx, ry0, h, initBandX0, initBandX1, rowActive);

        var cy = Math.Clamp(y - ry0, 0, h - 1);
        if (!rowActive[cy])
        {
            // When the cursor is in the blank inter-line spacing between two lines of text, snap cy to the
            // nearest active text row so moving inside a paragraph never drops to full-screen.
            var nearest = FindNearestActiveRow(rowActive, cy, maxDistance: nearY);
            if (nearest < 0) return default;
            cy = nearest;
        }

        var rowGap = Math.Max(3, (int)Math.Round(3 * scale));
        var minLineH = Math.Max(6, (int)Math.Round(8 * scale));
        var maxLineH = (int)Math.Round(72 * scale);

        var lineTop = cy;
        var lineBottom = cy;
        while (lineTop > 0 && HasActiveWithin(rowActive, lineTop - 1, -1, maxGap: rowGap)) lineTop--;
        while (lineBottom < h - 1 && HasActiveWithin(rowActive, lineBottom + 1, +1, maxGap: rowGap)) lineBottom++;

        var lineHeight = lineBottom - lineTop + 1;
        if (lineHeight < minLineH || lineHeight > maxLineH) return default;

        // Pass 1 horizontal scan: use generous minimum word gap even if the first character at the
        // start of the line was short (e.g. '一', '-', 'a'), so we never stop early before the end of the line.
        if (!FindLineHorizontalSpan(image, rx0, rx1, ry0 + lineTop, ry0 + lineBottom, x, Math.Max((int)Math.Round(16 * scale), lineHeight), out var lineLeft, out var lineRight))
            return default;

        // Pass 2 stabilization: Re-evaluate vertical row activity across the entire detected horizontal span [lineLeft..lineRight]
        // so tall characters anywhere in the line give the true lineTop/lineBottom, then re-scan horizontally.
        var spanBandX0 = Math.Max(rx0 + 2, lineLeft);
        var spanBandX1 = Math.Min(rx1 - 2, lineRight);
        if (spanBandX1 - spanBandX0 >= 24)
        {
            ComputeRowActivity(ctx, ry0, h, spanBandX0, spanBandX1, rowActive);
            while (lineTop > 0 && HasActiveWithin(rowActive, lineTop - 1, -1, maxGap: rowGap)) lineTop--;
            while (lineBottom < h - 1 && HasActiveWithin(rowActive, lineBottom + 1, +1, maxGap: rowGap)) lineBottom++;
            lineHeight = lineBottom - lineTop + 1;
            if (lineHeight >= minLineH && lineHeight <= maxLineH)
            {
                FindLineHorizontalSpan(image, rx0, rx1, ry0 + lineTop, ry0 + lineBottom, x, lineHeight, out lineLeft, out lineRight);
            }
        }

        var lineWidth = lineRight - lineLeft + 1;
        if (lineWidth < 16) return default;

        var lineRect = PixelRect.FromLTRB(
            Math.Max(roi.X, lineLeft - 4),
            Math.Max(roi.Y, ry0 + lineTop - 2),
            Math.Min(roi.Right, lineRight + 5),
            Math.Min(roi.Bottom, ry0 + lineBottom + 3));

        // Expand vertically to adjacent text lines that belong to the same column & paragraph/block.
        var maxLineGap = Math.Clamp((int)(lineHeight * 1.15), (int)Math.Round(5 * scale), (int)Math.Round(32 * scale));
        var blockTop = lineTop;
        var blockBottom = lineBottom;
        var blockLeft = lineLeft;
        var blockRight = lineRight;
        var lineCount = 1;

        var paraHalfBand = (int)Math.Round(160 * scale);
        var paraBandX0 = Math.Max(rx0 + 2, Math.Min(x - paraHalfBand, lineLeft));
        var paraBandX1 = Math.Min(rx1 - 2, Math.Max(x + paraHalfBand, lineRight));
        ComputeRowActivity(ctx, ry0, h, paraBandX0, paraBandX1, rowActive);

        var columnMarginTol = (int)Math.Round(36 * scale);

        // Scan upwards for adjacent lines in the same column
        var probeY = blockTop - 1;
        while (probeY > 0)
        {
            var gap = 0;
            while (probeY >= 0 && !rowActive[probeY] && gap <= maxLineGap) { probeY--; gap++; }
            if (probeY < 0 || gap > maxLineGap || !rowActive[probeY]) break;
            var prevBottom = probeY;
            var prevTop = prevBottom;
            while (prevTop > 0 && HasActiveWithin(rowActive, prevTop - 1, -1, maxGap: rowGap)) prevTop--;
            var prevH = prevBottom - prevTop + 1;
            if (prevH < 6 || prevH > lineHeight * 2) break;
            var seedX = Math.Clamp(x, blockLeft, blockRight);
            if (FindLineHorizontalSpan(image, rx0, rx1, ry0 + prevTop, ry0 + prevBottom, seedX, Math.Max(lineHeight, prevH), out var l, out var r) &&
                BelongsToSameColumn(blockLeft, blockRight, l, r, columnMarginTol))
            {
                blockTop = prevTop;
                blockLeft = Math.Min(blockLeft, l);
                blockRight = Math.Max(blockRight, r);
                lineCount++;
                probeY = prevTop - 1;
            }
            else break;
        }

        // Scan downwards for adjacent lines in the same column
        probeY = blockBottom + 1;
        while (probeY < h)
        {
            var gap = 0;
            while (probeY < h && !rowActive[probeY] && gap <= maxLineGap) { probeY++; gap++; }
            if (probeY >= h || gap > maxLineGap || !rowActive[probeY]) break;
            var nextTop = probeY;
            var nextBottom = nextTop;
            while (nextBottom < h - 1 && HasActiveWithin(rowActive, nextBottom + 1, +1, maxGap: rowGap)) nextBottom++;
            var nextH = nextBottom - nextTop + 1;
            if (nextH < 6 || nextH > lineHeight * 2) break;
            var seedX = Math.Clamp(x, blockLeft, blockRight);
            if (FindLineHorizontalSpan(image, rx0, rx1, ry0 + nextTop, ry0 + nextBottom, seedX, Math.Max(lineHeight, nextH), out var l, out var r) &&
                BelongsToSameColumn(blockLeft, blockRight, l, r, columnMarginTol))
            {
                blockBottom = nextBottom;
                blockLeft = Math.Min(blockLeft, l);
                blockRight = Math.Max(blockRight, r);
                lineCount++;
                probeY = nextBottom + 1;
            }
            else break;
        }

        if (lineCount >= 2)
        {
            var blockRect = PixelRect.FromLTRB(
                Math.Max(roi.X, blockLeft - 5),
                Math.Max(roi.Y, ry0 + blockTop - 3),
                Math.Min(roi.Right, blockRight + 6),
                Math.Min(roi.Bottom, ry0 + blockBottom + 4));

            if (blockRect.Width >= minTextWidth &&
                blockRect.Height >= minTextHeight &&
                blockRect.Area >= minTextArea)
            {
                results.Add(new SnapCandidate(blockRect, SnapKind.TextBlock, SnapSource.ImageEdge, Depth: 2, Label: "文本块"));
                return blockRect;
            }
        }

        return lineRect.Width >= minTextWidth ? lineRect : default;
    }

    private static bool BelongsToSameColumn(int blockLeft, int blockRight, int lineLeft, int lineRight, int marginTolerance)
    {
        var overlap = Math.Min(blockRight, lineRight) - Math.Max(blockLeft, lineLeft);
        if (overlap <= 0) return false;
        var minWidth = Math.Max(1, Math.Min(blockRight - blockLeft, lineRight - lineLeft));
        // Either significant horizontal overlap (>= 25% of narrower span) or aligned left margin.
        return overlap * 4 >= minWidth || Math.Abs(blockLeft - lineLeft) <= marginTolerance;
    }

    private static void ComputeRowActivity(EdgeSnapContext ctx, int ry0, int h, int bandX0, int bandX1, Span<bool> rowActive)
    {
        for (var ry = 0; ry < h; ry++)
        {
            rowActive[ry] = ctx.CountRowStrokes(ry0 + ry, bandX0, bandX1) >= 4;
        }
    }

    private static bool IsHorizontalStrokeEdge(byte[] pixels, int rowOffset, int px)
    {
        var cur = rowOffset + px * 4;
        // Check 1px and 2px horizontal deltas so ClearType/anti-aliased font strokes are reliably detected.
        return ColorDistSq(pixels, cur, cur - 4) >= 784 ||
               ColorDistSq(pixels, cur + 4, cur - 4) >= 1024;
    }

    private static int FindNearestActiveRow(ReadOnlySpan<bool> flags, int center, int maxDistance)
    {
        for (var d = 1; d <= maxDistance; d++)
        {
            var up = center - d;
            if (up >= 0 && flags[up]) return up;
            var down = center + d;
            if (down < flags.Length && flags[down]) return down;
        }
        return -1;
    }

    private static bool HasActiveWithin(ReadOnlySpan<bool> flags, int start, int step, int maxGap)
    {
        for (var i = 0; i <= maxGap; i++)
        {
            var idx = start + i * step;
            if (idx < 0 || idx >= flags.Length) return false;
            if (flags[idx]) return true;
        }
        return false;
    }

    private static bool FindLineHorizontalSpan(
        Bgra32Image image,
        int rx0,
        int rx1,
        int yTop,
        int yBottom,
        int seedX,
        int lineHeight,
        out int left,
        out int right)
    {
        var w = rx1 - rx0;
        var colActive = new bool[w];
        var bandHeight = Math.Max(1, yBottom - yTop + 1);

        for (var px = rx0 + 2; px < rx1 - 2; px++)
        {
            var strokeRows = 0;
            var verticalEdgeRows = 0;
            for (var py = yTop; py <= yBottom; py++)
            {
                var rowOffset = py * image.Stride;
                if (IsHorizontalStrokeEdge(image.Pixels, rowOffset, px))
                {
                    strokeRows++;
                    // Check if this column is a continuous vertical border line rather than a character glyph:
                    // A straight vertical border has nearly zero vertical color change between py and py-1.
                    if (py > yTop && ColorDistSq(image.Pixels, rowOffset + px * 4, (py - 1) * image.Stride + px * 4) <= 36)
                    {
                        verticalEdgeRows++;
                    }
                }
            }
            // If the column is a solid vertical container border spanning the full line height, do not treat it as text.
            if (bandHeight >= 10 && verticalEdgeRows >= bandHeight - 2) continue;
            if (strokeRows >= 1) colActive[px - rx0] = true;
        }

        // Bridge intra-line spaces, CJK full-width punctuation ('，', '。', '：'), and English word spaces.
        var maxWordGap = Math.Clamp((int)(lineHeight * 2.2), 22, 56);
        var cx = Math.Clamp(seedX - rx0, 0, w - 1);
        if (!colActive[cx])
        {
            // Snap cx to the nearest active glyph column within maxWordGap.
            var found = -1;
            for (var d = 1; d <= maxWordGap; d++)
            {
                if (cx - d >= 0 && colActive[cx - d]) { found = cx - d; break; }
                if (cx + d < w && colActive[cx + d]) { found = cx + d; break; }
            }
            if (found < 0)
            {
                left = right = 0;
                return false;
            }
            cx = found;
        }

        var l = cx;
        var r = cx;
        while (l > 0 && HasActiveWithin(colActive, l - 1, -1, maxWordGap)) l--;
        while (r < w - 1 && HasActiveWithin(colActive, r + 1, +1, maxWordGap)) r++;

        left = rx0 + l;
        right = rx0 + r;
        return right > left;
    }

    // ------------------------------------------------------------------ visual box / container detection

    private static void DetectVisualBoxes(
        EdgeSnapContext ctx,
        int x,
        int y,
        PixelRect roi,
        PixelRect detectedTextRect,
        double scale,
        List<SnapCandidate> results)
    {
        var minBoxW = (int)Math.Round(MinBoxWidth * scale);
        var minBoxH = (int)Math.Round(MinBoxHeight * scale);
        var minBoxArea = (long)Math.Round(MinBoxArea * scale * scale);

        var image = ctx.Image;
        var seed = SampleMedianColor(image, x, y, roi);

        var leftEdges = FindCandidateEdgesHorizontal(ctx, x, y, roi, direction: -1, seed, scale);
        var rightEdges = FindCandidateEdgesHorizontal(ctx, x, y, roi, direction: +1, seed, scale);
        var topEdges = FindCandidateEdgesVertical(ctx, x, y, roi, direction: -1, seed, scale);
        var bottomEdges = FindCandidateEdgesVertical(ctx, x, y, roi, direction: +1, seed, scale);

        if (leftEdges.Count == 0 || rightEdges.Count == 0 || topEdges.Count == 0 || bottomEdges.Count == 0)
            return;

        var candidates = new List<(PixelRect Rect, double Score)>();

        foreach (var l in leftEdges)
        foreach (var r in rightEdges)
        {
            var width = r - l;
            if (width < minBoxW) continue;
            foreach (var t in topEdges)
            foreach (var b in bottomEdges)
            {
                var height = b - t;
                if (height < minBoxH || (long)width * height < minBoxArea) continue;
                var rect = new PixelRect(l, t, width, height);
                if (!rect.Contains(x, y)) continue;
                if (SnapIndex.AreNearlyEqual(rect, roi)) continue;

                // If (x, y) is on a detected text line/block, any visual container box must enclose the text
                // (prevents glyph strokes inside a paragraph from being mistaken for small visual boxes).
                if (!detectedTextRect.IsEmpty &&
                    (rect.X > detectedTextRect.X + 4 || rect.Right < detectedTextRect.Right - 4 ||
                     rect.Y > detectedTextRect.Y + 4 || rect.Bottom < detectedTextRect.Bottom - 4))
                {
                    continue;
                }

                var score = ScoreRectangleEdges(ctx, rect);
                if (score >= 0.65)
                {
                    candidates.Add((rect, score));
                }
            }
        }

        if (candidates.Count == 0) return;

        candidates.Sort((a, b) =>
        {
            var areaA = (long)a.Rect.Width * a.Rect.Height;
            var areaB = (long)b.Rect.Width * b.Rect.Height;
            return areaA.CompareTo(areaB);
        });

        var kept = new List<PixelRect>(3);
        foreach (var (rect, _) in candidates)
        {
            if (kept.Any(k => SnapIndex.AreNearlyEqual(k, rect, tolerance: 6))) continue;
            if (!detectedTextRect.IsEmpty && SnapIndex.AreNearlyEqual(rect, detectedTextRect, tolerance: 6)) continue;
            kept.Add(rect);
            var depth = kept.Count == 1 ? 2 : 1;
            results.Add(new SnapCandidate(rect, SnapKind.VisualBox, SnapSource.ImageEdge, Depth: depth, Label: "区域"));
            if (kept.Count >= 3) break;
        }
    }

    private static List<int> FindCandidateEdgesHorizontal(
        EdgeSnapContext ctx,
        int x,
        int y,
        PixelRect roi,
        int direction,
        Bgra32 seed,
        double scale)
    {
        var image = ctx.Image;
        ReadOnlySpan<int> offsets = [0, -10, 10, -24, 24, -44, 44];
        var votes = new List<int>(12);
        var limit = direction < 0 ? roi.X + 1 : roi.Right - 2;
        var probeHalf = Math.Max(14, (int)Math.Round(18 * scale));
        var dedupeTol = Math.Max(3, (int)Math.Round(3 * scale));

        foreach (var rawDy in offsets)
        {
            var py = y + (int)Math.Round(rawDy * scale);
            if (py <= roi.Y || py >= roi.Bottom - 1) continue;
            var rowOffset = py * image.Stride;
            var prevGrad = 0;
            var foundSeedDeparture = false;
            var lineVotes = 0;

            var y0 = Math.Max(roi.Y + 1, py - probeHalf);
            var y1 = Math.Min(roi.Bottom - 1, py + probeHalf);
            var span = y1 - y0;
            if (span < 10) continue;

            for (var px = x + direction; direction < 0 ? px >= limit : px <= limit; px += direction)
            {
                var curIdx = rowOffset + px * 4;
                var prevIdx = rowOffset + (px - direction) * 4;
                var grad = ColorDistSq(image.Pixels, curIdx, prevIdx);

                var isCandidate = false;
                if (!foundSeedDeparture && rawDy == 0)
                {
                    var curColor = image.GetPixel(px, py);
                    if (curColor.DistanceSquared(seed) >= 324 && grad >= 144)
                    {
                        foundSeedDeparture = true;
                        isCandidate = true;
                    }
                }
                if (grad >= 324 && grad >= prevGrad)
                {
                    isCandidate = true;
                }
                prevGrad = grad;

                if (!isCandidate) continue;

                // Filter out text strokes and tiny icons in O(1): only accept columns that belong to a
                // continuous vertical structural boundary segment around py.
                var edgeX = direction < 0 ? px + 1 : px;
                var bestHits = Math.Max(
                    ctx.CountVertEdgeHits(px, y0, y1),
                    ctx.CountVertEdgeHits(edgeX, y0, y1));
                if (bestHits * 2 < span) continue;

                if (AddEdgeVote(votes, edgeX, dedupeTol, maxVotes: 12))
                {
                    lineVotes++;
                    if (lineVotes >= 4 || votes.Count >= 12) break;
                }
            }
            if (votes.Count >= 12) break;
        }
        return votes;
    }

    private static List<int> FindCandidateEdgesVertical(
        EdgeSnapContext ctx,
        int x,
        int y,
        PixelRect roi,
        int direction,
        Bgra32 seed,
        double scale)
    {
        var image = ctx.Image;
        ReadOnlySpan<int> offsets = [0, -12, 12, -28, 28, -56, 56];
        var votes = new List<int>(12);
        var limit = direction < 0 ? roi.Y + 1 : roi.Bottom - 2;
        var probeHalf = Math.Max(20, (int)Math.Round(24 * scale));
        var dedupeTol = Math.Max(3, (int)Math.Round(3 * scale));

        foreach (var rawDx in offsets)
        {
            var px = x + (int)Math.Round(rawDx * scale);
            if (px <= roi.X || px >= roi.Right - 1) continue;
            var prevGrad = 0;
            var foundSeedDeparture = false;
            var lineVotes = 0;

            var x0 = Math.Max(roi.X + 1, px - probeHalf);
            var x1 = Math.Min(roi.Right - 1, px + probeHalf);
            var span = x1 - x0;
            if (span < 12) continue;

            for (var py = y + direction; direction < 0 ? py >= limit : py <= limit; py += direction)
            {
                var curIdx = py * image.Stride + px * 4;
                var prevIdx = (py - direction) * image.Stride + px * 4;
                var grad = ColorDistSq(image.Pixels, curIdx, prevIdx);

                var isCandidate = false;
                if (!foundSeedDeparture && rawDx == 0)
                {
                    var curColor = image.GetPixel(px, py);
                    if (curColor.DistanceSquared(seed) >= 324 && grad >= 144)
                    {
                        foundSeedDeparture = true;
                        isCandidate = true;
                    }
                }
                if (grad >= 324 && grad >= prevGrad)
                {
                    isCandidate = true;
                }
                prevGrad = grad;

                if (!isCandidate) continue;

                // Filter out glyph tops/bottoms in O(1): only accept rows belonging to a continuous horizontal edge.
                var edgeY = direction < 0 ? py + 1 : py;
                var bestHits = Math.Max(
                    ctx.CountHorizEdgeHits(py, x0, x1),
                    ctx.CountHorizEdgeHits(edgeY, x0, x1));
                if (bestHits * 2 < span) continue;

                if (AddEdgeVote(votes, edgeY, dedupeTol, maxVotes: 12))
                {
                    lineVotes++;
                    if (lineVotes >= 4 || votes.Count >= 12) break;
                }
            }
            if (votes.Count >= 12) break;
        }
        return votes;
    }

    private static bool AddEdgeVote(List<int> list, int coord, int tolerance, int maxVotes)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (Math.Abs(list[i] - coord) <= tolerance) return false;
        }
        if (list.Count >= maxVotes) return false;
        list.Add(coord);
        return true;
    }

    /// <summary>
    /// Evaluates how well the 4 edges of <paramref name="r"/> align with actual visual boundaries using <c>O(1)</c>
    /// integral prefix queries and corner-inset tolerance so rounded-corner buttons/cards are accurately recognized.
    /// </summary>
    private static double ScoreRectangleEdges(EdgeSnapContext ctx, PixelRect r)
    {
        if (r.X <= 1 || r.Y <= 1 || r.Right >= ctx.Width - 1 || r.Bottom >= ctx.Height - 1)
            return 0;

        // Inset past potential rounded corners (up to 14px depending on box size) so curved corners don't penalize straight edges.
        var cornerInsetX = Math.Clamp(Math.Min(r.Width, r.Height) / 6, 2, 14);
        var cornerInsetY = Math.Clamp(Math.Min(r.Width, r.Height) / 6, 2, 14);

        var topScore = MeasureHorizontalEdgeIntegral(ctx, r.X + cornerInsetX, r.Right - cornerInsetX, r.Y);
        if (topScore < 0.65) return 0;

        var bottomScore = MeasureHorizontalEdgeIntegral(ctx, r.X + cornerInsetX, r.Right - cornerInsetX, r.Bottom);
        if (bottomScore < 0.65) return 0;

        var leftScore = MeasureVerticalEdgeIntegral(ctx, r.Y + cornerInsetY, r.Bottom - cornerInsetY, r.X);
        if (leftScore < 0.65) return 0;

        var rightScore = MeasureVerticalEdgeIntegral(ctx, r.Y + cornerInsetY, r.Bottom - cornerInsetY, r.Right);
        if (rightScore < 0.65) return 0;

        return (topScore + bottomScore + leftScore + rightScore) * 0.25;
    }

    private static double MeasureHorizontalEdgeIntegral(EdgeSnapContext ctx, int x0, int x1, int y)
    {
        x0 = Math.Clamp(x0, 1, ctx.Width - 2);
        x1 = Math.Clamp(x1, 1, ctx.Width - 2);
        var span = x1 - x0;
        if (span < 8) return 0;

        var quarter = Math.Max(2, span / 4);
        var bestScore = 0.0;

        // Check y and +-1px to tolerate anti-aliased / subpixel border positioning.
        for (var dy = -1; dy <= 1; dy++)
        {
            var py = y + dy;
            if (py <= 0 || py >= ctx.Height - 1) continue;

            var totalHits = ctx.CountHorizEdgeHits(py, x0, x1);
            var score = (double)totalHits / span;
            if (score <= bestScore) continue;

            var startHits = ctx.CountHorizEdgeHits(py, x0, x0 + quarter);
            var endHits = ctx.CountHorizEdgeHits(py, x1 - quarter, x1);
            if (startHits * 2 < quarter || endHits * 2 < quarter) continue;

            bestScore = score;
        }
        return bestScore;
    }

    private static double MeasureVerticalEdgeIntegral(EdgeSnapContext ctx, int y0, int y1, int x)
    {
        y0 = Math.Clamp(y0, 1, ctx.Height - 2);
        y1 = Math.Clamp(y1, 1, ctx.Height - 2);
        var span = y1 - y0;
        if (span < 6) return 0;

        var quarter = Math.Max(2, span / 4);
        var bestScore = 0.0;

        for (var dx = -1; dx <= 1; dx++)
        {
            var px = x + dx;
            if (px <= 0 || px >= ctx.Width - 1) continue;

            var totalHits = ctx.CountVertEdgeHits(px, y0, y1);
            var score = (double)totalHits / span;
            if (score <= bestScore) continue;

            var startHits = ctx.CountVertEdgeHits(px, y0, y0 + quarter);
            var endHits = ctx.CountVertEdgeHits(px, y1 - quarter, y1);
            if (startHits * 2 < quarter || endHits * 2 < quarter) continue;

            bestScore = score;
        }
        return bestScore;
    }

    private static Bgra32 SampleMedianColor(Bgra32Image image, int x, int y, PixelRect roi)
    {
        var c0 = image.GetPixel(x, y);
        var c1 = image.GetPixel(Math.Max(roi.X, x - 2), y);
        var c2 = image.GetPixel(Math.Min(roi.Right - 1, x + 2), y);
        return c0.DistanceSquared(c1) <= c0.DistanceSquared(c2) ? c0 : c1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ColorDistSq(byte[] p, int i, int j)
    {
        var db = p[i] - p[j];
        var dg = p[i + 1] - p[j + 1];
        var dr = p[i + 2] - p[j + 2];
        return db * db + dg * dg + dr * dr;
    }
}
