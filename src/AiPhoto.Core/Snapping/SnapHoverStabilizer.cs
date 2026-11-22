using AiPhoto.Core.Imaging;

namespace AiPhoto.Core.Snapping;

/// <summary>
/// Stabilizes hover-time snap target selection with hysteresis and dwell debouncing so moving the mouse
/// never causes frantic jumping between larger and smaller regions.
/// </summary>
public sealed class SnapHoverStabilizer
{
    /// <summary>Dwell time (ms) before switching to a sibling/smaller region after leaving the current box.</summary>
    public const long LeaveSwitchDwellMs = 45;

    /// <summary>Dwell time (ms) before switching to a different box while the cursor is still inside the current box.</summary>
    public const long InsideSwitchDwellMs = 110;

    /// <summary>Dwell time (ms) before expanding to a much larger container (&gt; 3× area), preventing gap flashes.</summary>
    public const long ExpansionDwellMs = 160;

    /// <summary>Logical cursor speed (logical px / ms) above which rapid sweeping suppresses in-box switches.</summary>
    public const double FastSweepLogicalPxPerMs = 0.65;

    /// <summary>Logical jitter tolerance (logical px) preserving a manual wheel/Tab level choice before clicking.</summary>
    public const double ManualAnchorToleranceLogicalPx = 16.0;

    private IReadOnlyList<SnapCandidate> _committedCandidates = [];
    private int _committedLevel;
    private PixelRect? _committedRect;

    private IReadOnlyList<SnapCandidate> _pendingCandidates = [];
    private int _pendingLevel;
    private PixelRect? _pendingRect;
    private long _pendingSinceMs;
    private long _pendingRequiredDwellMs;
    private bool _pendingCanFastSettleOnStop;

    private bool _manualOverride;
    private double _manualAnchorX;
    private double _manualAnchorY;

    private bool _hasLastSample;
    private double _lastX;
    private double _lastY;
    private long _lastTimestampMs;
    private double _smoothedLogicalSpeed;

    public IReadOnlyList<SnapCandidate> CommittedCandidates => _committedCandidates;
    public int CommittedLevel => _committedLevel;
    public PixelRect? CommittedRect => _committedRect;
    public bool IsManualOverride => _manualOverride;
    public bool HasPending => _pendingRect.HasValue;

    public void Reset()
    {
        _committedCandidates = [];
        _committedLevel = 0;
        _committedRect = null;
        ClearPending();
        _manualOverride = false;
        _hasLastSample = false;
        _smoothedLogicalSpeed = 0;
    }

    /// <summary>
    /// Applies an explicit user hierarchy step (mouse wheel or Tab / Shift+Tab) immediately without debounce.
    /// </summary>
    public bool StepLevel(int delta, double anchorX, double anchorY)
    {
        if (_committedCandidates.Count <= 1) return false;
        var nextLevel = Math.Clamp(_committedLevel + delta, 0, _committedCandidates.Count - 1);
        _committedLevel = nextLevel;
        _committedRect = _committedCandidates[nextLevel].Rect;
        _manualOverride = true;
        _manualAnchorX = anchorX;
        _manualAnchorY = anchorY;
        ClearPending();
        return true;
    }

    /// <summary>
    /// Processes a new cursor sample and candidate stack, returning <c>true</c> if the committed target changed.
    /// </summary>
    public bool Update(
        double x,
        double y,
        IReadOnlyList<SnapCandidate> candidates,
        double dpiScale,
        long timestampMs,
        bool preserveCurrentIfPresent = false)
    {
        var scale = Math.Clamp(dpiScale, 1.0, 4.0);
        UpdateCursorSpeed(x, y, scale, timestampMs);

        if (candidates.Count == 0)
        {
            if (_committedRect is null) return false;
            _committedCandidates = [];
            _committedLevel = 0;
            _committedRect = null;
            _manualOverride = false;
            ClearPending();
            return true;
        }

        // Preserve explicit manual wheel/Tab selection against hand jitter before clicking.
        if (_manualOverride && _committedRect is { } manualRect)
        {
            var anchorTol = ManualAnchorToleranceLogicalPx * scale;
            var nearAnchor = Math.Abs(x - _manualAnchorX) <= anchorTol && Math.Abs(y - _manualAnchorY) <= anchorTol;
            if (nearAnchor)
            {
                var match = FindEquivalentIndex(candidates, manualRect, scale);
                if (match >= 0)
                {
                    _committedCandidates = candidates;
                    _committedLevel = match;
                    _committedRect = candidates[match].Rect;
                    ClearPending();
                    return false;
                }
                return false;
            }
            _manualOverride = false;
        }

        var proposedLevel = SnapIndex.ChooseDefaultLevel(candidates, scale);
        if (preserveCurrentIfPresent && _committedRect is { } preserved)
        {
            var match = FindEquivalentIndex(candidates, preserved, scale);
            if (match >= 0) proposedLevel = match;
        }
        var proposedRect = candidates[proposedLevel].Rect;

        // First hover sample: commit immediately so the overlay responds right away on capture open.
        if (_committedRect is not { } curRect)
        {
            Commit(candidates, proposedLevel);
            return true;
        }

        // Still targeting visually the same region: refresh candidate list (for wheel/Tab) without jitter.
        if (SnapIndex.AreVisuallyEquivalent(curRect, proposedRect, scale))
        {
            _committedCandidates = candidates;
            _committedLevel = proposedLevel;
            ClearPending();
            return false;
        }

        var px = (int)Math.Round(x);
        var py = (int)Math.Round(y);
        var cursorInsideCurrent = curRect.Contains(px, py);
        var currentStillInStack = FindEquivalentIndex(candidates, curRect, scale) >= 0;

        // If the user is rapidly sweeping across the screen while still inside the current region,
        // wait until movement slows down before switching to a nested/alternate candidate.
        if (cursorInsideCurrent && _smoothedLogicalSpeed > FastSweepLogicalPxPerMs)
        {
            // Keep tracking the pending target timestamp fresh so it commits cleanly once the cursor settles.
            SetPending(candidates, proposedLevel, proposedRect, timestampMs, InsideSwitchDwellMs, scale, resetTimer: true, canFastSettleOnStop: false);
            return false;
        }

        var isLargeExpansion = proposedRect.Area > curRect.Area * 3L;
        long requiredDwellMs;
        var canFastSettleOnStop = false;
        if (isLargeExpansion)
        {
            requiredDwellMs = ExpansionDwellMs;
        }
        else if (cursorInsideCurrent)
        {
            requiredDwellMs = currentStillInStack ? InsideSwitchDwellMs : ExpansionDwellMs;
        }
        else
        {
            // Cursor deliberately left the current box for a different sibling/neighbor region.
            // While sweeping fast across intermediate cards keep a longer dwell; once the cursor stops, settle briskly.
            requiredDwellMs = _smoothedLogicalSpeed > FastSweepLogicalPxPerMs ? InsideSwitchDwellMs : LeaveSwitchDwellMs;
            canFastSettleOnStop = true;
        }

        SetPending(candidates, proposedLevel, proposedRect, timestampMs, requiredDwellMs, scale, resetTimer: false, canFastSettleOnStop);
        return TryCommitPending(timestampMs);
    }

    /// <summary>
    /// Evaluates whether a pending hover transition has satisfied its dwell duration (called on a timer when the mouse stops).
    /// Returns <c>true</c> if the pending target was committed.
    /// </summary>
    public bool Tick(long timestampMs)
    {
        if (!_pendingRect.HasValue) return false;
        // Decay speed while the cursor is stationary so a pending switch after a brisk move settles promptly.
        if (_hasLastSample && timestampMs - _lastTimestampMs >= LeaveSwitchDwellMs)
        {
            _smoothedLogicalSpeed = 0;
            if (_pendingCanFastSettleOnStop)
            {
                _pendingRequiredDwellMs = Math.Min(_pendingRequiredDwellMs, LeaveSwitchDwellMs);
            }
        }
        return TryCommitPending(timestampMs);
    }

    private void SetPending(
        IReadOnlyList<SnapCandidate> candidates,
        int level,
        PixelRect rect,
        long timestampMs,
        long requiredDwellMs,
        double scale,
        bool resetTimer,
        bool canFastSettleOnStop)
    {
        if (!resetTimer && _pendingRect is { } existing && SnapIndex.AreVisuallyEquivalent(existing, rect, scale))
        {
            _pendingCandidates = candidates;
            _pendingLevel = level;
            _pendingRect = rect;
            _pendingRequiredDwellMs = Math.Min(_pendingRequiredDwellMs, requiredDwellMs);
            _pendingCanFastSettleOnStop = _pendingCanFastSettleOnStop || canFastSettleOnStop;
            return;
        }

        _pendingCandidates = candidates;
        _pendingLevel = level;
        _pendingRect = rect;
        _pendingSinceMs = timestampMs;
        _pendingRequiredDwellMs = requiredDwellMs;
        _pendingCanFastSettleOnStop = canFastSettleOnStop;
    }

    private bool TryCommitPending(long timestampMs)
    {
        if (!_pendingRect.HasValue) return false;
        if (timestampMs - _pendingSinceMs < _pendingRequiredDwellMs) return false;
        Commit(_pendingCandidates, _pendingLevel);
        return true;
    }

    private void Commit(IReadOnlyList<SnapCandidate> candidates, int level)
    {
        _committedCandidates = candidates;
        _committedLevel = Math.Clamp(level, 0, candidates.Count - 1);
        _committedRect = candidates[_committedLevel].Rect;
        ClearPending();
    }

    private void ClearPending()
    {
        _pendingCandidates = [];
        _pendingLevel = 0;
        _pendingRect = null;
        _pendingSinceMs = 0;
        _pendingRequiredDwellMs = 0;
        _pendingCanFastSettleOnStop = false;
    }

    private void UpdateCursorSpeed(double x, double y, double scale, long timestampMs)
    {
        if (!_hasLastSample)
        {
            _hasLastSample = true;
            _lastX = x;
            _lastY = y;
            _lastTimestampMs = timestampMs;
            _smoothedLogicalSpeed = 0;
            return;
        }

        var dt = timestampMs - _lastTimestampMs;
        if (dt <= 0) return;

        var distLogical = double.Hypot(x - _lastX, y - _lastY) / scale;
        var instantSpeed = distLogical / dt;
        _smoothedLogicalSpeed = dt >= 120
            ? instantSpeed
            : _smoothedLogicalSpeed * 0.55 + instantSpeed * 0.45;
        _lastX = x;
        _lastY = y;
        _lastTimestampMs = timestampMs;
    }

    private static int FindEquivalentIndex(IReadOnlyList<SnapCandidate> candidates, PixelRect target, double scale)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (SnapIndex.AreVisuallyEquivalent(candidates[i].Rect, target, scale)) return i;
        }
        return -1;
    }
}
