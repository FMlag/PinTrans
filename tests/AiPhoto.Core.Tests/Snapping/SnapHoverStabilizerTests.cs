using AiPhoto.Core.Imaging;
using AiPhoto.Core.Snapping;

namespace AiPhoto.Core.Tests.Snapping;

public sealed class SnapHoverStabilizerTests
{
    private static readonly SnapCandidate SmallCard = new(
        new PixelRect(120, 120, 160, 80), SnapKind.Control, SnapSource.UiAutomation, Depth: 3, Label: "小卡片");

    private static readonly SnapCandidate LeftPanel = new(
        new PixelRect(100, 100, 360, 300), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "左面板");

    private static readonly SnapCandidate RightPanel = new(
        new PixelRect(480, 100, 360, 300), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "右面板");

    private static readonly SnapCandidate MainWindow = new(
        new PixelRect(50, 50, 1200, 800), SnapKind.Window, SnapSource.Window, Depth: 0, Label: "窗口");

    [Fact]
    public void FirstHover_CommitsImmediatelyAtStabilityFirstDefaultLevel()
    {
        var stab = new SnapHoverStabilizer();
        var stack = new[] { SmallCard, LeftPanel, MainWindow };

        var changed = stab.Update(150, 150, stack, dpiScale: 1.0, timestampMs: 1000);

        Assert.True(changed);
        // Should default to LeftPanel (>= 240x140 & area >= 48k), NOT SmallCard (160x80).
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);
        Assert.Equal(1, stab.CommittedLevel);
    }

    [Fact]
    public void CrossingGapBetweenPanels_DoesNotFlashToFullWindow()
    {
        var stab = new SnapHoverStabilizer();
        Assert.True(stab.Update(440, 200, [LeftPanel, MainWindow], 1.0, timestampMs: 1000));
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // Cursor enters the 20px gap between LeftPanel and RightPanel at t=1020ms: only MainWindow is under cursor.
        var flashed = stab.Update(470, 200, [MainWindow], 1.0, timestampMs: 1020);
        Assert.False(flashed);
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // Cursor reaches RightPanel 30ms later (t=1050ms): MainWindow never flashed; pending transitions to RightPanel.
        Assert.False(stab.Update(495, 200, [RightPanel, MainWindow], 1.0, timestampMs: 1050));
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // After brief leave-switch dwell (t=1100ms), RightPanel commits cleanly.
        Assert.True(stab.Tick(timestampMs: 1100));
        Assert.Equal(RightPanel.Rect, stab.CommittedRect);
    }

    [Fact]
    public void StationaryOnEmptyWindowSpace_ExpandsAfterExpansionDwell()
    {
        var stab = new SnapHoverStabilizer();
        stab.Update(440, 200, [LeftPanel, MainWindow], 1.0, timestampMs: 1000);

        // Move into empty window area at t=1030ms and stop moving.
        Assert.False(stab.Update(900, 200, [MainWindow], 1.0, timestampMs: 1030));
        Assert.False(stab.Tick(timestampMs: 1150)); // 120ms < 160ms expansion dwell
        Assert.True(stab.Tick(timestampMs: 1200));  // 170ms >= 160ms
        Assert.Equal(MainWindow.Rect, stab.CommittedRect);
    }

    [Fact]
    public void FastSweepInsideCurrentPanel_DoesNotHijackToNestedSubPanel()
    {
        var stab = new SnapHoverStabilizer();
        var subPanel = new SnapCandidate(
            new PixelRect(120, 120, 260, 200), SnapKind.Panel, SnapSource.UiAutomation, Depth: 3, Label: "子面板");

        // Start inside LeftPanel outside subPanel.
        stab.Update(420, 200, [LeftPanel, MainWindow], 1.0, timestampMs: 1000);
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // Fast sweep (120px in 20ms = 6 px/ms >> FastSweepLogicalPxPerMs) across subPanel.
        Assert.False(stab.Update(300, 200, [subPanel, LeftPanel, MainWindow], 1.0, timestampMs: 1020));
        Assert.False(stab.Update(180, 200, [subPanel, LeftPanel, MainWindow], 1.0, timestampMs: 1040));
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // Once the mouse stops on subPanel and dwells for >= InsideSwitchDwellMs, it commits smoothly.
        Assert.True(stab.Tick(timestampMs: 1160));
        Assert.Equal(subPanel.Rect, stab.CommittedRect);
    }

    [Fact]
    public void ManualStepLevel_CommitsImmediatelyAndSurvivesSmallHandJitter()
    {
        var stab = new SnapHoverStabilizer();
        var stack = new[] { SmallCard, LeftPanel, MainWindow };
        stab.Update(160, 160, stack, dpiScale: 1.5, timestampMs: 1000);
        Assert.Equal(LeftPanel.Rect, stab.CommittedRect);

        // Wheel down to manually pick SmallCard.
        Assert.True(stab.StepLevel(-1, anchorX: 160, anchorY: 160));
        Assert.Equal(SmallCard.Rect, stab.CommittedRect);
        Assert.True(stab.IsManualOverride);

        // Small 10px hand jitter at 150% DPI (< 16 * 1.5 = 24px) must keep SmallCard locked.
        Assert.False(stab.Update(170, 168, stack, dpiScale: 1.5, timestampMs: 1050));
        Assert.Equal(SmallCard.Rect, stab.CommittedRect);
        Assert.True(stab.IsManualOverride);

        // Large movement (> 24px) releases manual lock and returns to normal stabilized hovering.
        stab.Update(220, 168, stack, dpiScale: 1.5, timestampMs: 1200);
        Assert.False(stab.IsManualOverride);
    }
}
