using System.Text;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Ocr;

namespace AiPhoto.Core.Translation;

/// <summary>A coherent paragraph or UI text unit assembled from one or more local OCR lines.</summary>
public sealed record OcrTextBlock(PixelRect Bounds, string SourceText);

/// <summary>
/// Merges reading-order OCR lines belonging to the same paragraph/column into coherent blocks so text
/// translation gets full sentence context and in-place rendering fills each paragraph cleanly.
/// </summary>
public static class OcrBlockGrouper
{
    public static IReadOnlyList<OcrTextBlock> GroupLines(IReadOnlyList<OcrLineResult> sortedLines)
    {
        if (sortedLines.Count == 0) return [];

        var result = new List<OcrTextBlock>(sortedLines.Count);
        var currentLines = new List<OcrLineResult> { sortedLines[0] };
        var currentBounds = sortedLines[0].Bounds;

        for (var i = 1; i < sortedLines.Count; i++)
        {
            var next = sortedLines[i];
            var prev = currentLines[^1];

            if (ShouldMergeIntoParagraph(prev.Bounds, currentBounds, next.Bounds))
            {
                currentLines.Add(next);
                currentBounds = currentBounds.Union(next.Bounds);
            }
            else
            {
                EmitBlock(currentLines, currentBounds, result);
                currentLines.Clear();
                currentLines.Add(next);
                currentBounds = next.Bounds;
            }
        }

        EmitBlock(currentLines, currentBounds, result);
        return result;
    }

    private static bool ShouldMergeIntoParagraph(PixelRect prevLine, PixelRect blockBounds, PixelRect nextLine)
    {
        // Keep side-by-side table cells / labels on the same visual row separate.
        if (OcrLayoutAnalyzer.AreOnSameVisualRow(prevLine, nextLine)) return false;

        var prevH = Math.Max(8, prevLine.Height);
        var nextH = Math.Max(8, nextLine.Height);
        var minH = Math.Min(prevH, nextH);
        var maxH = Math.Max(prevH, nextH);

        // Headings vs body text have distinct line heights: keep them separate.
        if (maxH > minH * 1.45) return false;

        var avgH = (prevH + nextH) * 0.5;
        var gapY = nextLine.Y - prevLine.Bottom;
        if (gapY < -minH * 0.3 || gapY > Math.Max(14, avgH * 0.95)) return false;

        // Horizontal alignment / overlap check so separate columns or unrelated widgets never merge.
        var overlapX = Math.Min(blockBounds.Right, nextLine.Right) - Math.Max(blockBounds.X, nextLine.X);
        var minW = Math.Max(1, Math.Min(blockBounds.Width, nextLine.Width));
        var leftAligned = Math.Abs(blockBounds.X - nextLine.X) <= Math.Max(24, avgH * 1.6);
        var centerAligned = Math.Abs((blockBounds.X + blockBounds.Right) - (nextLine.X + nextLine.Right)) <= Math.Max(28, avgH * 1.8);

        if (overlapX <= 0) return false;
        return overlapX >= minW * 0.35 || (leftAligned && overlapX >= minW * 0.15) || (centerAligned && overlapX >= minW * 0.4);
    }

    private static void EmitBlock(List<OcrLineResult> lines, PixelRect bounds, List<OcrTextBlock> output)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].Text.Trim();
            if (text.Length == 0) continue;
            if (sb.Length > 0)
            {
                var prevLast = sb[^1];
                var curFirst = text[0];
                if (prevLast == '-' && char.IsAsciiLetter(curFirst))
                {
                    // Rejoin hyphenated English word wrapped across lines.
                    sb.Length--;
                }
                else if (!OcrTextFormatter.IsCjkOrFullwidthPunctuation(prevLast) &&
                         !OcrTextFormatter.IsCjkOrFullwidthPunctuation(curFirst))
                {
                    sb.Append(' ');
                }
            }
            sb.Append(text);
        }

        var merged = sb.ToString().Trim();
        if (merged.Length > 0)
        {
            output.Add(new OcrTextBlock(bounds, merged));
        }
    }

    /// <summary>Splits blocks into evenly sized batches for concurrent pure-text translation.</summary>
    public static IReadOnlyList<IReadOnlyList<(int Index, OcrTextBlock Block)>> PartitionBatches(
        IReadOnlyList<OcrTextBlock> blocks,
        int maxConcurrency,
        int minBlocksPerBatch = 8)
    {
        if (blocks.Count == 0) return [];
        maxConcurrency = Math.Clamp(maxConcurrency, 1, 6);
        var batchCount = blocks.Count <= minBlocksPerBatch
            ? 1
            : Math.Clamp((int)Math.Ceiling((double)blocks.Count / minBlocksPerBatch), 1, maxConcurrency);

        var batches = new List<IReadOnlyList<(int, OcrTextBlock)>>(batchCount);
        var baseSize = blocks.Count / batchCount;
        var extra = blocks.Count % batchCount;
        var cursor = 0;

        for (var b = 0; b < batchCount; b++)
        {
            var size = baseSize + (b < extra ? 1 : 0);
            var list = new List<(int, OcrTextBlock)>(size);
            for (var k = 0; k < size; k++)
            {
                list.Add((cursor, blocks[cursor]));
                cursor++;
            }
            batches.Add(list);
        }
        return batches;
    }
}
