using AiPhoto.Core.Imaging;

namespace AiPhoto.Core.Snapping;

/// <summary>
/// Thread-safe hierarchy index of snappable regions (monitors, top-level windows in Z-order, child HWNDs,
/// UI Automation subtrees, and on-demand image-detected visual boxes).
/// </summary>
public sealed class SnapIndex
{
    public const int MinCandidateSize = 14;
    /// <summary>Minimum logical width (at 100% DPI) for child controls, cards, panels, and text blocks.</summary>
    public const int MinChildWidth = 120;
    /// <summary>Minimum logical height (at 100% DPI) for child controls, cards, panels, and text blocks.</summary>
    public const int MinChildHeight = 60;
    /// <summary>Minimum logical area (at 100% DPI) for child candidates.</summary>
    public const int MinChildArea = MinChildWidth * MinChildHeight;
    /// <summary>Preferred logical width (at 100% DPI) for the default hover level (stability-first).</summary>
    public const int DefaultPreferredWidth = 240;
    /// <summary>Preferred logical height (at 100% DPI) for the default hover level (stability-first).</summary>
    public const int DefaultPreferredHeight = 140;
    /// <summary>Preferred logical area (at 100% DPI) for the default hover level (stability-first).</summary>
    public const int DefaultPreferredArea = 48_000;
    public const int MinTextWidth = 120;
    public const int MinTextHeight = 60;
    public const int DedupeTolerancePixels = 3;
    /// <summary>Logical edge tolerance (at 100% DPI) for merging visually equivalent wrapper containers.</summary>
    public const int WrapperMergeToleranceLogicalPx = 12;
    /// <summary>Minimum area ratio for collapsing a thin padding wrapper into its enclosed container.</summary>
    public const double WrapperMergeAreaRatio = 0.85;

    private readonly object _gate = new();
    private readonly List<SnapCandidate> _monitors = [];
    private readonly List<(PixelRect Rect, double DpiScale)> _monitorScales = [];
    private readonly List<SnapCandidate> _windows = [];
    private readonly Dictionary<int, List<SnapCandidate>> _childHwndsByWindow = [];
    private readonly Dictionary<int, List<SnapCandidate>> _uiaByWindow = [];
    private int _version;

    public SnapIndex(PixelRect canvasBounds)
    {
        CanvasBounds = canvasBounds;
    }

    public PixelRect CanvasBounds { get; }

    /// <summary>Incremented whenever asynchronous UI Automation candidates are added.</summary>
    public int Version => Volatile.Read(ref _version);

    public void AddMonitor(PixelRect rect, string? label = null, double dpiScale = 1.0)
    {
        var clipped = rect.Intersect(CanvasBounds);
        if (clipped.Width < MinCandidateSize || clipped.Height < MinCandidateSize) return;
        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        lock (_gate)
        {
            _monitors.Add(new SnapCandidate(clipped, SnapKind.Monitor, SnapSource.Monitor, Depth: 0, WindowIndex: -1, Label: label ?? "全屏"));
            _monitorScales.Add((clipped, scale));
        }
    }

    /// <summary>Returns the DPI scale factor of the monitor containing <c>(x, y)</c>, or <c>1.0</c>.</summary>
    public double GetDpiScaleAt(int x, int y)
    {
        lock (_gate) return GetDpiScaleAtUnlocked(x, y);
    }

    private double GetDpiScaleAtUnlocked(int x, int y)
    {
        for (var i = 0; i < _monitorScales.Count; i++)
        {
            if (_monitorScales[i].Rect.Contains(x, y)) return _monitorScales[i].DpiScale;
        }
        return _monitorScales.Count > 0 ? _monitorScales[0].DpiScale : 1.0;
    }

    private double GetDpiScaleForRectUnlocked(PixelRect r)
        => GetDpiScaleAtUnlocked(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>
    /// Registers a top-level window in front-to-back Z-order (first added = topmost) along with its synchronous Win32 child HWNDs.
    /// Returns the assigned window index.
    /// </summary>
    public int AddWindow(PixelRect rect, string? title = null, IEnumerable<SnapCandidate>? childHwnds = null)
    {
        var clipped = rect.Intersect(CanvasBounds);
        lock (_gate)
        {
            var index = _windows.Count;
            var label = string.IsNullOrWhiteSpace(title) ? "窗口" : $"窗口 · {Truncate(title!, 28)}";
            _windows.Add(new SnapCandidate(clipped, SnapKind.Window, SnapSource.Window, Depth: 0, WindowIndex: index, Label: label));

            if (childHwnds is not null && !clipped.IsEmpty)
            {
                var list = new List<SnapCandidate>();
                foreach (var child in childHwnds)
                {
                    var cr = child.Rect.Intersect(clipped);
                    if (!IsValidChildCandidate(cr, child.Kind, GetDpiScaleForRectUnlocked(cr)) || AreNearlyEqual(cr, clipped)) continue;
                    list.Add(child with { Rect = cr, WindowIndex = index });
                }
                if (list.Count > 0) _childHwndsByWindow[index] = list;
            }
            return index;
        }
    }

    /// <summary>Replaces the UI Automation candidate list for a window (called from the background UIA worker).</summary>
    public void SetWindowUiaCandidates(int windowIndex, IReadOnlyList<SnapCandidate> candidates)
    {
        lock (_gate)
        {
            if (windowIndex < 0 || windowIndex >= _windows.Count) return;
            var winRect = _windows[windowIndex].Rect;
            if (winRect.IsEmpty) return;

            var list = new List<SnapCandidate>(candidates.Count);
            foreach (var c in candidates)
            {
                var cr = c.Rect.Intersect(winRect);
                if (!IsValidChildCandidate(cr, c.Kind, GetDpiScaleForRectUnlocked(cr)) || AreNearlyEqual(cr, winRect)) continue;
                list.Add(c with { Rect = cr, WindowIndex = windowIndex, Source = SnapSource.UiAutomation });
            }
            _uiaByWindow[windowIndex] = list;
            Interlocked.Increment(ref _version);
        }
    }

    public bool HasUiaCandidates(int windowIndex)
    {
        lock (_gate) return _uiaByWindow.ContainsKey(windowIndex);
    }

    /// <summary>True when UIA or Win32 child enumeration produced at least one valid child region for <paramref name="windowIndex"/>.</summary>
    public bool HasStructuredChildren(int windowIndex)
    {
        lock (_gate)
        {
            return (_uiaByWindow.TryGetValue(windowIndex, out var uia) && uia.Count > 0) ||
                   (_childHwndsByWindow.TryGetValue(windowIndex, out var hwnds) && hwnds.Count > 0);
        }
    }

    /// <summary>Returns the frontmost top-level window index containing <c>(x, y)</c>, or -1 if none.</summary>
    public int TopWindowIndexAt(int x, int y)
    {
        lock (_gate)
        {
            for (var i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Rect.Contains(x, y)) return i;
            }
            return -1;
        }
    }

    public PixelRect GetWindowRect(int windowIndex)
    {
        lock (_gate)
        {
            return windowIndex >= 0 && windowIndex < _windows.Count ? _windows[windowIndex].Rect : default;
        }
    }

    /// <summary>
    /// Returns the hierarchy stack of snappable regions at canvas point <c>(x, y)</c>, ordered from smallest
    /// (innermost child control / text line) to largest (containing window, then monitor).
    /// </summary>
    public IReadOnlyList<SnapCandidate> Query(int x, int y, IReadOnlyList<SnapCandidate>? extraCandidates = null)
    {
        var raw = new List<SnapCandidate>(32);

        lock (_gate)
        {
            var topWin = -1;
            for (var i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Rect.Contains(x, y))
                {
                    topWin = i;
                    break;
                }
            }

            if (topWin >= 0)
            {
                var win = _windows[topWin];
                raw.Add(win);

                // Only child controls of the frontmost window at (x, y) are visible; controls of background windows
                // are occluded by topWin at this cursor position.
                if (_uiaByWindow.TryGetValue(topWin, out var uiaList))
                {
                    foreach (var c in uiaList)
                    {
                        if (c.Rect.Contains(x, y)) raw.Add(c);
                    }
                }
                if (_childHwndsByWindow.TryGetValue(topWin, out var hwndList))
                {
                    foreach (var c in hwndList)
                    {
                        if (c.Rect.Contains(x, y)) raw.Add(c);
                    }
                }

                if (extraCandidates is not null)
                {
                    foreach (var extra in extraCandidates)
                    {
                        var cr = extra.Rect.Intersect(win.Rect);
                        if (IsValidChildCandidate(cr, extra.Kind, GetDpiScaleForRectUnlocked(cr)) &&
                            ContainsOrNearExtraCandidate(cr, extra.Kind, x, y) && !AreNearlyEqual(cr, win.Rect))
                        {
                            raw.Add(extra with { Rect = cr, WindowIndex = topWin });
                        }
                    }
                }

                // If topWin is a small popup/dialog inside a larger parent window behind it, allow scrolling up to the larger window.
                for (var i = topWin + 1; i < _windows.Count; i++)
                {
                    if (_windows[i].Rect.Contains(x, y) && _windows[i].Area > win.Area)
                    {
                        raw.Add(_windows[i]);
                    }
                }
            }
            else if (extraCandidates is not null)
            {
                foreach (var extra in extraCandidates)
                {
                    var cr = extra.Rect.Intersect(CanvasBounds);
                    if (IsValidChildCandidate(cr, extra.Kind, GetDpiScaleForRectUnlocked(cr)) && ContainsOrNearExtraCandidate(cr, extra.Kind, x, y))
                    {
                        raw.Add(extra with { Rect = cr });
                    }
                }
            }

            foreach (var m in _monitors)
            {
                if (m.Rect.Contains(x, y)) raw.Add(m);
            }
        }

        if (raw.Count <= 1) return raw;

        var scale = GetDpiScaleAt(x, y);

        // Sort from smallest (most specific child) to largest (window -> monitor).
        raw.Sort(CompareHierarchy);

        // Deduplicate candidates with nearly identical bounds or thin padding wrappers so wheel/Tab
        // and hover movement never flicker between visually equivalent nested layers.
        var result = new List<SnapCandidate>(raw.Count);
        foreach (var candidate in raw)
        {
            var merged = false;
            for (var i = 0; i < result.Count; i++)
            {
                if (ShouldMergeCandidates(result[i], candidate, scale))
                {
                    result[i] = PickPreferred(result[i], candidate);
                    merged = true;
                    break;
                }
            }
            if (!merged) result.Add(candidate);
        }
        return result;
    }

    /// <summary>
    /// Selects the default hover level from a smallest-to-largest candidate stack using a stability-first heuristic:
    /// prefers substantial panels/regions (&gt;= ~240×140 logical px, area &gt;= 48,000) over deeply nested smaller boxes,
    /// while leaving finer levels reachable via mouse wheel down / Shift+Tab.
    /// </summary>
    public static int ChooseDefaultLevel(IReadOnlyList<SnapCandidate> candidates, double dpiScale = 1.0)
    {
        if (candidates.Count <= 1) return 0;

        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        var prefW = (int)Math.Round(DefaultPreferredWidth * scale);
        var prefH = (int)Math.Round(DefaultPreferredHeight * scale);
        var prefArea = (long)Math.Round(DefaultPreferredArea * scale * scale);

        var firstWindowIndex = -1;
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.Kind == SnapKind.Monitor) continue;
            if (c.Kind == SnapKind.Window && firstWindowIndex < 0) firstWindowIndex = i;

            if (c.Rect.Width >= prefW && c.Rect.Height >= prefH && c.Area >= prefArea)
            {
                return i;
            }
        }

        if (firstWindowIndex >= 0) return firstWindowIndex;
        return 0;
    }

    private static bool ShouldMergeCandidates(SnapCandidate a, SnapCandidate b, double scale)
    {
        var edgeTol = Math.Max(DedupeTolerancePixels, (int)Math.Round(WrapperMergeToleranceLogicalPx * scale));
        if (AreNearlyEqual(a.Rect, b.Rect, edgeTol)) return true;

        // Keep top-level Window and Monitor distinct (e.g., maximized window vs full screen with taskbar)
        // unless their edges are already within edgeTol above.
        if (a.Kind == SnapKind.Monitor || b.Kind == SnapKind.Monitor) return false;

        return IsThinWrapperPair(a.Rect, b.Rect);
    }

    public static bool AreVisuallyEquivalent(PixelRect a, PixelRect b, double dpiScale = 1.0)
    {
        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        var edgeTol = Math.Max(DedupeTolerancePixels, (int)Math.Round(WrapperMergeToleranceLogicalPx * scale));
        return AreNearlyEqual(a, b, edgeTol) || IsThinWrapperPair(a, b);
    }

    private static bool IsThinWrapperPair(PixelRect a, PixelRect b)
    {
        var inter = a.Intersect(b);
        if (inter.IsEmpty) return false;
        var areaA = (long)a.Width * a.Height;
        var areaB = (long)b.Width * b.Height;
        var minArea = Math.Min(areaA, areaB);
        var maxArea = Math.Max(areaA, areaB);
        if (maxArea <= 0 || minArea <= 0) return false;
        var interArea = (long)inter.Width * inter.Height;
        return (double)interArea / minArea >= WrapperMergeAreaRatio &&
               (double)minArea / maxArea >= WrapperMergeAreaRatio;
    }

    private static int CompareHierarchy(SnapCandidate a, SnapCandidate b)
    {
        // Monitors always go last, after top-level windows.
        var aIsMonitor = a.Kind == SnapKind.Monitor;
        var bIsMonitor = b.Kind == SnapKind.Monitor;
        if (aIsMonitor != bIsMonitor) return aIsMonitor ? 1 : -1;

        var areaCmp = a.Area.CompareTo(b.Area);
        if (areaCmp != 0) return areaCmp;

        var kindCmp = a.Kind.CompareTo(b.Kind);
        if (kindCmp != 0) return kindCmp;

        // Deeper node in the UI tree comes before its shallower wrapper of the same size.
        var depthCmp = b.Depth.CompareTo(a.Depth);
        if (depthCmp != 0) return depthCmp;

        return b.Source.CompareTo(a.Source);
    }

    private static SnapCandidate PickPreferred(SnapCandidate a, SnapCandidate b)
    {
        // Keep Window/Monitor exact bounds when a child panel covers the entire window/monitor.
        if (a.Kind is SnapKind.Window or SnapKind.Monitor && b.Kind is not (SnapKind.Window or SnapKind.Monitor)) return a;
        if (b.Kind is SnapKind.Window or SnapKind.Monitor && a.Kind is not (SnapKind.Window or SnapKind.Monitor)) return b;

        if (a.Source != b.Source) return a.Source > b.Source ? a : b;
        // Prefer the slightly outer wrapper container so moving onto border padding doesn't drop out of the region.
        if (a.Area != b.Area) return a.Area > b.Area ? a : b;
        if (a.Kind != b.Kind) return a.Kind < b.Kind ? a : b;
        if (a.Depth != b.Depth) return a.Depth > b.Depth ? a : b;
        if (!string.IsNullOrWhiteSpace(b.Label) && string.IsNullOrWhiteSpace(a.Label)) return b;
        return a;
    }

    private static bool ContainsOrNearExtraCandidate(PixelRect r, SnapKind kind, int x, int y)
    {
        if (r.Contains(x, y)) return true;
        // Allow text lines/blocks detected around (x, y) to remain active when the cursor crosses inter-line whitespace.
        return kind == SnapKind.TextBlock && new PixelRect(r.X - 6, r.Y - 18, r.Width + 12, r.Height + 36).Contains(x, y);
    }

    public static bool IsValidChildCandidate(PixelRect r, SnapKind kind, double dpiScale = 1.0)
    {
        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        var minWidth = (int)Math.Round(MinChildWidth * scale);
        var minHeight = (int)Math.Round(MinChildHeight * scale);
        var minArea = (long)Math.Round(MinChildArea * scale * scale);

        if (r.Width < minWidth || r.Height < minHeight) return false;
        if ((long)r.Width * r.Height < minArea) return false;

        if (kind == SnapKind.TextBlock)
        {
            var minTextW = (int)Math.Round(MinTextWidth * scale);
            var minTextH = (int)Math.Round(MinTextHeight * scale);
            if (r.Width < minTextW || r.Height < minTextH) return false;
        }
        return true;
    }

    public static bool AreNearlyEqual(PixelRect a, PixelRect b, int tolerance = DedupeTolerancePixels)
        => Math.Abs(a.X - b.X) <= tolerance &&
           Math.Abs(a.Y - b.Y) <= tolerance &&
           Math.Abs(a.Right - b.Right) <= tolerance &&
           Math.Abs(a.Bottom - b.Bottom) <= tolerance;

    private static string Truncate(string text, int maxChars)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= maxChars ? clean : clean[..maxChars] + "…";
    }
}
