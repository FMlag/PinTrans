using AiPhoto.Core.Imaging;
using AiPhoto.Core.Snapping;

namespace AiPhoto.Core.Tests.Snapping;

public sealed class EdgeRectDetectorTests
{
    [Fact]
    public void DetectAroundPoint_FindsBlockCardAndOuterPanel_WhileIgnoringSmallButton()
    {
        var img = new Bgra32Image(600, 400);
        FillRect(img, new PixelRect(0, 0, 600, 400), new Bgra32(240, 240, 240));
        // Outer card: (80, 60, 400, 260) white with gray border
        var cardRect = new PixelRect(80, 60, 400, 260);
        FillRect(img, cardRect, new Bgra32(255, 255, 255));
        DrawBorder(img, cardRect, new Bgra32(180, 180, 180));

        // Inner block widget: (140, 110, 180, 90) >= 120x60
        var widgetRect = new PixelRect(140, 110, 180, 90);
        FillRect(img, widgetRect, new Bgra32(246, 124, 47));

        // Small button: (140, 230, 110, 38) < 120x60 -> must NOT be snapped
        var smallButtonRect = new PixelRect(140, 230, 110, 38);
        FillRect(img, smallButtonRect, new Bgra32(60, 140, 240));

        var onWidget = EdgeRectDetector.DetectAroundPoint(img, 180, 140, img.Bounds);
        Assert.Contains(onWidget, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, widgetRect, tolerance: 4));
        Assert.Contains(onWidget, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));

        var onSmallButton = EdgeRectDetector.DetectAroundPoint(img, 180, 248, img.Bounds);
        Assert.DoesNotContain(onSmallButton, c => SnapIndex.AreNearlyEqual(c.Rect, smallButtonRect, tolerance: 6));
        Assert.Contains(onSmallButton, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));
    }

    [Fact]
    public void DetectAroundPoint_EmitsMultiLineTextBlock_AndOmitsSingleTextLine()
    {
        var img = new Bgra32Image(500, 300);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));

        // Draw 4 simulated text lines (total block height ~92px >= 60px) from x=100..320
        DrawSimulatedTextLine(img, x0: 100, x1: 320, y0: 60, height: 14, new Bgra32(30, 30, 30));
        DrawSimulatedTextLine(img, x0: 100, x1: 300, y0: 84, height: 14, new Bgra32(30, 30, 30));
        DrawSimulatedTextLine(img, x0: 100, x1: 310, y0: 108, height: 14, new Bgra32(30, 30, 30));
        DrawSimulatedTextLine(img, x0: 100, x1: 260, y0: 132, height: 14, new Bgra32(30, 30, 30));

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 180, 90, img.Bounds);

        Assert.DoesNotContain(candidates, c => c.Label == "文本行");

        var block = candidates.FirstOrDefault(c => c.Label == "文本块");
        Assert.False(block.Rect.IsEmpty);
        Assert.InRange(block.Rect.X, 92, 104);
        Assert.InRange(block.Rect.Right, 315, 330);
        Assert.InRange(block.Rect.Y, 54, 62);
        Assert.InRange(block.Rect.Bottom, 144, 154);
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
    public void DetectAroundPoint_StandaloneSingleTextLine_IsNotSnapped()
    {
        var img = new Bgra32Image(1200, 220);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(28, 28, 28);

        DrawSimulatedTextLine(img, x0: 80, x1: 900, y0: 98, height: 16, ink);

        var candidates = EdgeRectDetector.DetectAroundPoint(img, 180, 106, img.Bounds);
        Assert.Empty(candidates);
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
        Assert.Empty(candidates);
    }

    [Fact]
    public void DetectAroundPoint_FindsRoundedCornerCard_AndRespectsDpiScale()
    {
        var img = new Bgra32Image(500, 320);
        var bg = new Bgra32(242, 242, 245);
        FillRect(img, img.Bounds, bg);

        // Rounded card at (100, 80, 180, 90) with corner radius = 10px:
        // Valid at 100% DPI (>= 120x60), rejected at 200% DPI (< 240x120 physical px).
        var cardRect = new PixelRect(100, 80, 180, 90);
        FillRoundedRect(img, cardRect, radius: 10, new Bgra32(235, 100, 36));

        var at100 = EdgeRectDetector.DetectAroundPoint(img, 180, 120, img.Bounds, dpiScale: 1.0);
        Assert.Contains(at100, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));

        var at200 = EdgeRectDetector.DetectAroundPoint(img, 180, 120, img.Bounds, dpiScale: 2.0);
        Assert.DoesNotContain(at200, c => SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));
    }

    [Fact]
    public void DetectAroundPoint_TwoColumnText_DoesNotMergeRightColumnIntoLeftParagraph()
    {
        var img = new Bgra32Image(600, 260);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(30, 30, 30);

        // Left column at x=40..190, 4 lines spanning y=40..130 (height ~90px >= 60px)
        DrawSimulatedTextLine(img, x0: 40, x1: 190, y0: 40, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 40, x1: 180, y0: 64, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 40, x1: 188, y0: 88, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 40, x1: 172, y0: 112, height: 14, ink);

        // Right column at x=290..470, 4 lines spanning y=40..130
        DrawSimulatedTextLine(img, x0: 290, x1: 470, y0: 40, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 290, x1: 460, y0: 64, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 290, x1: 465, y0: 88, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 290, x1: 450, y0: 112, height: 14, ink);

        var leftCandidates = EdgeRectDetector.DetectAroundPoint(img, 100, 70, img.Bounds);
        var leftBlock = leftCandidates.FirstOrDefault(c => c.Label == "文本块");

        Assert.False(leftBlock.Rect.IsEmpty);
        Assert.InRange(leftBlock.Rect.X, 32, 46);
        Assert.InRange(leftBlock.Rect.Right, 184, 202);
    }

    [Fact]
    public void InterLineGap_SnapsToParagraphTextBlockInsteadOfFallingBackToFullWindow()
    {
        var img = new Bgra32Image(600, 300);
        FillRect(img, img.Bounds, new Bgra32(255, 255, 255));
        var ink = new Bgra32(28, 28, 28);

        // Four text lines separated by 12px blank inter-line gaps (total block height ~92px >= 60px)
        DrawSimulatedTextLine(img, x0: 80, x1: 360, y0: 60, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 80, x1: 350, y0: 86, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 80, x1: 360, y0: 112, height: 14, ink);
        DrawSimulatedTextLine(img, x0: 80, x1: 340, y0: 138, height: 14, ink);

        var snapIndex = new SnapIndex(img.Bounds);
        snapIndex.AddWindow(img.Bounds, "WholeWindow");

        // Cursor at y=106 (right in the middle of the blank gap between lines 2 and 3)
        var extra = EdgeRectDetector.DetectAroundPoint(img, 180, 106, img.Bounds);
        var queryResult = snapIndex.Query(180, 106, extra);

        Assert.NotEmpty(queryResult);
        // The smallest/default snapped candidate (index 0) must be the multi-line text block, NOT the 600x300 window.
        Assert.Equal("文本块", queryResult[0].Label);
        Assert.InRange(queryResult[0].Rect.Height, 80, 110);
    }

    [Fact]
    public void DetectAroundPoint_CardContainingDenseText_StillFindsEnclosingCard()
    {
        var img = new Bgra32Image(700, 420);
        FillRect(img, img.Bounds, new Bgra32(235, 238, 242));

        // Card with distinct border and dense text lines inside it.
        var cardRect = new PixelRect(90, 60, 460, 280);
        FillRect(img, cardRect, new Bgra32(255, 255, 255));
        DrawBorder(img, cardRect, new Bgra32(160, 165, 175));

        var ink = new Bgra32(30, 30, 30);
        for (var row = 0; row < 6; row++)
        {
            DrawSimulatedTextLine(img, x0: 120, x1: 510, y0: 95 + row * 28, height: 14, ink);
        }

        // Hover directly on top of text strokes in the middle of the card:
        // edge scanning must NOT get saturated by glyph strokes and must still detect cardRect.
        var candidates = EdgeRectDetector.DetectAroundPoint(img, 300, 155, img.Bounds);
        Assert.Contains(candidates, c => c.Kind == SnapKind.VisualBox && SnapIndex.AreNearlyEqual(c.Rect, cardRect, tolerance: 4));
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
