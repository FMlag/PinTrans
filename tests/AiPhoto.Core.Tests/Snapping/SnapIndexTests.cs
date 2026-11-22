using AiPhoto.Core.Imaging;
using AiPhoto.Core.Snapping;

namespace AiPhoto.Core.Tests.Snapping;

public sealed class SnapIndexTests
{
    [Fact]
    public void Query_ReturnsHierarchyFromSmallestControlToWindowToMonitor()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 1920, 1080));
        index.AddMonitor(new PixelRect(0, 0, 1920, 1080), "主显示器");

        var childPanel = new SnapCandidate(new PixelRect(120, 120, 400, 300), SnapKind.Panel, SnapSource.ChildHwnd, Depth: 1, Label: "面板");
        var winIdx = index.AddWindow(new PixelRect(100, 100, 800, 600), "记事本", [childPanel]);

        var uiaCard = new SnapCandidate(new PixelRect(150, 150, 160, 80), SnapKind.Control, SnapSource.UiAutomation, Depth: 3, Label: "卡片 · 详情");
        index.SetWindowUiaCandidates(winIdx, [uiaCard]);

        var stack = index.Query(160, 160);

        Assert.Equal(4, stack.Count);
        Assert.Equal("卡片 · 详情", stack[0].DisplayLabel);
        Assert.Equal(new PixelRect(150, 150, 160, 80), stack[0].Rect);

        Assert.Equal("面板", stack[1].DisplayLabel);
        Assert.Equal(new PixelRect(120, 120, 400, 300), stack[1].Rect);

        Assert.Equal("窗口 · 记事本", stack[2].DisplayLabel);
        Assert.Equal(new PixelRect(100, 100, 800, 600), stack[2].Rect);

        Assert.Equal("主显示器", stack[3].DisplayLabel);
        Assert.Equal(new PixelRect(0, 0, 1920, 1080), stack[3].Rect);
    }

    [Fact]
    public void Query_IgnoresChildControlsOfOccludedBackgroundWindow()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 1920, 1080));
        index.AddMonitor(new PixelRect(0, 0, 1920, 1080));

        // Topmost window (Z = 0) covers (200, 200)
        var frontIdx = index.AddWindow(new PixelRect(150, 150, 300, 300), "前端弹窗");
        // Background window (Z = 1) also covers (200, 200) and has a panel right at (200, 200)
        var backPanel = new SnapCandidate(new PixelRect(160, 160, 160, 80), SnapKind.Panel, SnapSource.ChildHwnd, Depth: 2, Label: "后台面板");
        var backIdx = index.AddWindow(new PixelRect(50, 50, 1000, 800), "主窗口", [backPanel]);

        var stackAtOverlap = index.Query(200, 200);

        // Background panel is occluded by front window, so it must NOT appear in the stack at (200, 200).
        Assert.DoesNotContain(stackAtOverlap, c => c.Label == "后台面板");
        Assert.Equal("窗口 · 前端弹窗", stackAtOverlap[0].DisplayLabel);
        // The larger main window behind the small dialog is still available when scrolling up past the dialog.
        Assert.Equal("窗口 · 主窗口", stackAtOverlap[1].DisplayLabel);

        // Outside the front window, at (600, 600), the background window is the topmost window at that point.
        var backCard2 = new SnapCandidate(new PixelRect(560, 560, 180, 90), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "可见卡片");
        index.SetWindowUiaCandidates(backIdx, [backCard2]);
        var stackAtExposed = index.Query(600, 600);
        Assert.Equal("可见卡片", stackAtExposed[0].DisplayLabel);
        Assert.Equal(frontIdx, index.TopWindowIndexAt(200, 200));
        Assert.Equal(backIdx, index.TopWindowIndexAt(600, 600));
    }

    [Fact]
    public void Query_DeduplicatesNearlyIdenticalRects_PreferringRicherSource()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 1920, 1080));
        var childHwnd = new SnapCandidate(new PixelRect(200, 200, 180, 80), SnapKind.Control, SnapSource.ChildHwnd, Depth: 1, Label: "Edit");
        var winIdx = index.AddWindow(new PixelRect(100, 100, 600, 400), "编辑器", [childHwnd]);

        // UIA reports the same control within 2px with a richer label, plus a wrapper pane of identical size.
        var uiaWrapper = new SnapCandidate(new PixelRect(201, 200, 179, 80), SnapKind.Panel, SnapSource.UiAutomation, Depth: 1, Label: "面板");
        var uiaInput = new SnapCandidate(new PixelRect(200, 200, 180, 80), SnapKind.Control, SnapSource.UiAutomation, Depth: 2, Label: "输入框 · 备注");
        index.SetWindowUiaCandidates(winIdx, [uiaWrapper, uiaInput]);

        var stack = index.Query(220, 215);

        // Only 2 items: the deduplicated control and the window (not 3 duplicate control rects).
        Assert.Equal(2, stack.Count);
        Assert.Equal("输入框 · 备注", stack[0].DisplayLabel);
        Assert.Equal(SnapSource.UiAutomation, stack[0].Source);
    }

    [Fact]
    public void Query_ClipsChildCandidatesToWindowAndCanvasBounds()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 1000, 800));
        var winIdx = index.AddWindow(new PixelRect(100, 100, 400, 300), "浏览");

        // Offscreen/overflowing scrolled web element extending beyond the window bottom
        var overflowing = new SnapCandidate(new PixelRect(120, 250, 200, 400), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "长列表");
        index.SetWindowUiaCandidates(winIdx, [overflowing]);

        var stack = index.Query(150, 300);
        Assert.Equal(new PixelRect(120, 250, 200, 150), stack[0].Rect);
    }

    [Fact]
    public void Query_RejectsSmallControlsAndScalesThresholdWithMonitorDpi()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 3840, 2160));
        // 4K monitor at 200% DPI => minimum physical child size is 240x120
        index.AddMonitor(new PixelRect(0, 0, 3840, 2160), "4K", dpiScale: 2.0);
        var winIdx = index.AddWindow(new PixelRect(100, 100, 2000, 1200), "浏览器");

        var smallButton = new SnapCandidate(new PixelRect(200, 200, 100, 40), SnapKind.Control, SnapSource.UiAutomation, Depth: 3, Label: "小按钮");
        var singleLineText = new SnapCandidate(new PixelRect(200, 200, 500, 40), SnapKind.TextBlock, SnapSource.UiAutomation, Depth: 3, Label: "单行文本");
        var tooSmallFor200Dpi = new SnapCandidate(new PixelRect(200, 200, 180, 90), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "100%够大但200%偏小");
        var largeCard = new SnapCandidate(new PixelRect(200, 200, 320, 180), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "卡片");
        index.SetWindowUiaCandidates(winIdx, [smallButton, singleLineText, tooSmallFor200Dpi, largeCard]);

        var stack = index.Query(220, 220);

        Assert.DoesNotContain(stack, c => c.Label == "小按钮");
        Assert.DoesNotContain(stack, c => c.Label == "单行文本");
        Assert.DoesNotContain(stack, c => c.Label == "100%够大但200%偏小");
        Assert.Equal("卡片", stack[0].DisplayLabel);
    }

    [Fact]
    public void Query_MergesThinPaddingWrappers_WhileKeepingMaximizedWindowAndMonitorDistinct()
    {
        var index = new SnapIndex(new PixelRect(0, 0, 1920, 1080));
        index.AddMonitor(new PixelRect(0, 0, 1920, 1080), "全屏", dpiScale: 1.0);
        // Maximized window excluding 48px taskbar (area ratio ~95.5% of monitor, edge diff = 48px > 12px)
        var winIdx = index.AddWindow(new PixelRect(0, 0, 1920, 1032), "主应用");

        // Outer wrapper panel (100, 100, 500, 400) and inner content div with 8px padding (108, 108, 484, 384)
        var outer = new SnapCandidate(new PixelRect(100, 100, 500, 400), SnapKind.Panel, SnapSource.UiAutomation, Depth: 2, Label: "外层面板");
        var inner = new SnapCandidate(new PixelRect(108, 108, 484, 384), SnapKind.Panel, SnapSource.UiAutomation, Depth: 3, Label: "内层面板");
        index.SetWindowUiaCandidates(winIdx, [outer, inner]);

        var stack = index.Query(200, 200);

        // Inner & outer padding wrappers collapse into 1 panel (preferring outer), while Window and Monitor stay separate.
        Assert.Equal(3, stack.Count);
        Assert.Equal(outer.Rect, stack[0].Rect);
        Assert.Equal(SnapKind.Window, stack[1].Kind);
        Assert.Equal(SnapKind.Monitor, stack[2].Kind);
    }

    [Fact]
    public void ChooseDefaultLevel_PrefersMajorPanel_AndFallsBackToPopupWindowOverMonitor()
    {
        var smallCard = new SnapCandidate(new PixelRect(120, 120, 160, 80), SnapKind.Control, SnapSource.UiAutomation);
        var majorPanel = new SnapCandidate(new PixelRect(100, 100, 320, 240), SnapKind.Panel, SnapSource.UiAutomation);
        var window = new SnapCandidate(new PixelRect(50, 50, 1000, 700), SnapKind.Window, SnapSource.Window);
        var monitor = new SnapCandidate(new PixelRect(0, 0, 1920, 1080), SnapKind.Monitor, SnapSource.Monitor);

        Assert.Equal(1, SnapIndex.ChooseDefaultLevel([smallCard, majorPanel, window, monitor], dpiScale: 1.0));

        // When only a small popup dialog (< 240x140) and monitor exist, still default to the popup window, not full screen.
        var smallDialog = new SnapCandidate(new PixelRect(200, 200, 200, 110), SnapKind.Window, SnapSource.Window);
        Assert.Equal(0, SnapIndex.ChooseDefaultLevel([smallDialog, monitor], dpiScale: 1.0));
    }
}
