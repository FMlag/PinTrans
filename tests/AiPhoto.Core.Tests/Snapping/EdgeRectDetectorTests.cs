using AiPhoto.Core.Imaging;
using AiPhoto.Core.Snapping;

namespace AiPhoto.Core.Tests.Snapping;

public sealed class EdgeRectDetectorTests
{
    [Fact]
    public void DetectAroundPoint_FindsSolidFilledButtonAndOuterCard()
    {
        var img = new Bgra32Image(600, 400);
        FillRect(img, new PixelRect(0, 0, 600, 400), new Bgra32(240, 240, 240));
        // Outer card: (80, 60, 400, 260) white with gray border
        var cardRect = new PixelRect(80, 60, 400, 260);
        FillRect(img, cardRect, new Bgra32(255, 255, 255));
        DrawBorder(img, cardRect, new Bgra32(180, 180, 180));

        // Inner blue button: (140, 120, 120, 40)
        var buttonRect = new PixelRect(140, 120, 120, 40);
        FillRect(img, buttonRect, new Bgra32(246, 124, 47));

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 180, 140, img.Bounds);

        Assert.Contains(candidates, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, buttonRect, tolerance: 4));
        Assert.Contains(candidates, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));
    }

    [Fact]
    public void DetectAroundPoint_FindsSingleTextLineAndMultiLineTextBlock()
    {
        var img = new Bgra32Image(500, 300);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));

        // Draw 3 simulated text lines at y=80..94, y=104..118, y=128..142 from x=100..320
        DrawSimulatedTextLine(img, x0: 100, x1: 320, y0: 80, height: 14, new Bgra32(30, 30, 30));
        DrawSimulatedTextLine(img, x0: 100, x1: 300, y0: 104, height: 14, new Bgra32(30, 30, 30));
        DrawSimulatedTextLine(img, x0: 100, x1: 260, y0: 128, height: 14, new Bgra32(30, 30, 30));

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 180, 110, img.Bounds);

        var line = candidates.FirstOrDefault(c => c.Label == "文本行");
        var block = candidates.FirstOrDefault(c => c.Label == "文本块");

        Assert.False(line.Rect.IsEmpty);
        Assert.InRange(line.Rect.Y, 98, 106);
        Assert.InRange(line.Rect.Height, 12, 24);
        Assert.InRange(line.Rect.X, 92, 104);
        Assert.InRange(line.Rect.Right, 296, 310);

        Assert.False(block.Rect.IsEmpty);
        Assert.InRange(block.Rect.Y, 74, 82);
        Assert.InRange(block.Rect.Bottom, 140, 150);
    }

    [Fact]
    public void DetectAroundPoint_UniformImage_ReturnsEmpty()
    {
        var img = new Bgra32Image(300, 200);
        FillRect(img, img.Bounds, new Bgra32(128, 128, 128));

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 150, 100, img.Bounds);
        Assert.Empty(candidates);
    }

    [Fact]
    public void DetectAroundPoint_LongTextLine_ReturnsFullLineFromBothLineStartAndLineEnd()
    {
        var img = new Bgra32Image(1200, 220);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(28, 28, 28);

        // Start of line has a short character (like '一' or '-') at x=80..98, y=104..108,
        // followed by a long 820px line of normal height (16px) at x=104..900, y=98..114,
        // including punctuation gaps of ~18px near the end of the line.
        DrawSimulatedTextLine(img, x0: 80, x1: 98, y0: 104, height: 5, ink);
        DrawSimulatedTextLine(img, x0: 104, x1: 760, y0: 98, height: 16, ink);
        // 18px punctuation/word gap at x=760..778, then trailing characters at x=778..900
        DrawSimulatedTextLine(img, x0: 778, x1: 900, y0: 98, height: 16, ink);

        var fromStart = EdgeRectDetector.DetectAroundPoint(img, 88, 106, img.Bounds)
            .FirstOrDefault(c => c.Label == "文本行");
        var fromEnd = EdgeRectDetector.DetectAroundPoint(img, 885, 106, img.Bounds)
            .FirstOrDefault(c => c.Label == "文本行");

        Assert.False(fromStart.Rect.IsEmpty);
        Assert.False(fromEnd.Rect.IsEmpty);
        // Hovering at line start must include the trailing characters up to ~900, matching line end.
        Assert.InRange(fromStart.Rect.X, 72, 84);
        Assert.InRange(fromStart.Rect.Right, 895, 912);
        Assert.True(SnapIndex.AreNearlyEqual(fromStart.Rect, fromEnd.Rect, tolerance: 4));
    }

    [Fact]
    public void DetectAroundPoint_RejectsSingleCharacterAndVerticalTwoCharFragments()
    {
        var img = new Bgra32Image(400, 300);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(25, 25, 25);

        // Draw two vertically stacked single characters ("上下两个字"), each ~18x16px
        DrawSimulatedTextLine(img, x0: 150, x1: 168, y0: 90, height: 16, ink);
        DrawSimulatedTextLine(img, x0: 150, x1: 168, y0: 114, height: 16, ink);

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 158, 98, img.Bounds);
        Assert.DoesNotContain(candidates, c => c.Rect.Width < 50);
    }

    [Fact]
    public void DetectAroundPoint_FindsRoundedCornerButton()
    {
        var img = new Bgra32Image(400, 260);
        var bg = new Bgra32(242, 242, 245);
        FillRect(img, img.Bounds, bg);

        // Draw a modern rounded-corner button at (100, 80, 160, 44) with corner radius = 10px
        var buttonRect = new PixelRect(100, 80, 160, 44);
        FillRoundedRect(img, buttonRect, radius: 10, new Bgra32(235, 100, 36));

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 180, 102, img.Bounds);
        Assert.Contains(candidates, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, buttonRect, tolerance: 4));
    }

    [Fact]
    public void DetectAroundPoint_TwoColumnText_DoesNotMergeRightColumnIntoLeftParagraph()
    {
        var img = new Bgra32Image(600, 260);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(30, 30, 30);

        // Left column at x=40..180, lines at y=60 and y=86
        DrawSimulatedTextLine(img, x0: 40, x1: 180, y0: 60, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 40, x1: 170, y0: 86, height: 14, ink);

        // Right column at x=280..460, lines at y=60 and y=86
        DrawSimulatedTextLine(img, x0: 280, x1: 460, y0: 60, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 280, x1: 450, y0: 86, height: 14, ink);

        var leftCandidates = EdgeRectDetector.DetectAroundPoint(img, 100, 66, img.Bounds);
        var leftBlock = leftCandidates.FirstOrDefault(c => c.Label == "文本块");

        Assert.False(leftBlock.Rect.IsEmpty);
        Assert.InRange(leftBlock.Rect.X, 32, 46);
        Assert.InRange(leftBlock.Rect.Right, 174, 192);
    }

    [Fact]
    public void InterLineGap_SnapsToNearestTextLineInsteadOfFallingBackToFullWindow()
    {
        var img = new Bgra32Image(600, 300);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(28, 28, 28);

        // Two text lines separated by a 16px blank inter-line gap (y=90..106)
        DrawSimulatedTextLine(img, x0: 80, x1: 360, y0: 76, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 80, x1: 340, y0: 106, height: 14, ink);

        var snapIndex = new SnapIndex(img.Bounds);
        snapIndex.AddWindow(img.Bounds, "WholeWindow");

        // Cursor at y=98 (right in the middle of the blank gap between the two lines)
        var extra = EdgeRectDetector.DetectAroundPoint(img, 180, 98, img.Bounds);
        var queryResult = snapIndex.Query(180, 98, extra);

        Assert.NotEmpty(queryResult);
        // The smallest/default snapped candidate (index 0) must be a single text line, NOT the 600x300 window!
        Assert.Equal("文本行", queryResult[0].Label);
        Assert.True(queryResult[0].Rect.Height < 30);
    }

    private static void FillRoundedRect(Bgra32Image img, PixelRect rect, int radius, Bgra32 color)
    {
        for (var y = rect.Y; y < rect.Bottom; y++)
        {
            for (var x = rect.X; x < rect.Right; x++)
            {
                var dx = 0;
                if (x < rect.X + radius) dx = rect.X + radius - x;
                else if (x >= rect.Right - radius) dx = x - (rect.Right - radius - 1);

                var dy = 0;
                if (y < rect.Y + radius) dy = rect.Y + radius - y;
                else if (y >= rect.Bottom - radius) dy = y - (rect.Bottom - radius - 1);

                if (dx * dx + dy * dy <= radius * radius)
                {
                    img.SetPixel(x, y, color);
                }
            }
        }
    }

    private static void FillRect(Bgra32Image img, PixelRect rect, Bgra32 color)
    {
        var r = rect.Intersect(img.Bounds);
        for (var y = r.Y; y < r.Bottom; y++)
        for (var x = r.X; x < r.Right; x++)
            img.SetPixel(x, y, color);
    }

    private static void DrawBorder(Bgra32Image img, PixelRect rect, Bgra32 color)
    {
        for (var x = rect.X; x < rect.Right; x++)
        {
            img.SetPixel(x, rect.Y, color);
            img.SetPixel(x, rect.Bottom - 1, color);
        }
        for (var y = rect.Y; y < rect.Bottom; y++)
        {
            img.SetPixel(rect.X, y, color);
            img.SetPixel(rect.Right - 1, y, color);
        }
    }

    private static void DrawSimulatedTextLine(Bgra32Image img, int x0, int x1, int y0, int height, Bgra32 ink)
    {
        // Alternating vertical/horizontal glyph strokes everyfew pixels to mimic real text characters
        for (var y = y0; y < y0 + height; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var charIndex = (x - x0) / 10;
                var inCharX = (x - x0) % 10;
                if (inCharX is >= 1 and <= 7 && ((inCharX + y + charIndex) % 2 == 0))
                {
                    img.SetPixel(x, y, ink);
                }
            }
        }
    }
}
