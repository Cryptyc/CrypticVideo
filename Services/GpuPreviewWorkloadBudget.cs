namespace CrypticVideo.Services;

/// <summary>
/// Hysteretic native compositor cost and DXGI memory pressure. Timestamp
/// execution is preferred; older DLLs use an explicitly labelled wall-time
/// fallback. Only safe quality boundaries may act on the recommendation.
/// </summary>
internal sealed class GpuPreviewWorkloadBudget
{
    private double _estimatedMs;
    private int _samples;
    private int _overBudgetRun;
    private int _healthyRun;
    private int _memoryHighRun, _memoryHealthyRun;
    private bool _memoryPressured;
    internal bool MemoryPressured => _memoryPressured;

    internal double EstimatedRenderMs => _estimatedMs;
    private int _slowWindows;
    internal int SlowWindows => Math.Max(_slowWindows, _memoryPressured ? 2 : 0);
    internal int SampleCount => _samples;

    private bool _hasNativeTiming;
    private int _missingTiming, _missingMemory;

    internal void ObserveFrame(double wallMilliseconds, double? gpuMilliseconds,
        double framesPerSecond)
    {
        if (gpuMilliseconds is { } gpu && double.IsFinite(gpu) && gpu >= 0 &&
            gpu <= 5000)
        {
            _missingTiming = 0;
            if (!_hasNativeTiming)
            {
                ResetTiming();
                _hasNativeTiming = true;
            }
            ObserveRender(Math.Max(.001, gpu), framesPerSecond);
        }
        else
        {
            // An occasional disjoint query must not pollute hardware
            // estimates. Persistent loss switches back to a wall estimator
            // rather than freezing the last cost/pressure forever.
            if (_hasNativeTiming && ++_missingTiming >= 4) ResetTiming();
            if (!_hasNativeTiming) ObserveRender(wallMilliseconds, framesPerSecond);
        }
    }

    internal void ObserveRender(double wallMilliseconds, double framesPerSecond)
    {
        if (!double.IsFinite(wallMilliseconds) ||
            wallMilliseconds <= 0 || wallMilliseconds > 5000 ||
            !double.IsFinite(framesPerSecond) || framesPerSecond <= 0)
            return;
        // Forget cost changes smoothly across a live effect edit, but
        // react quickly enough to sustained overload.
        _estimatedMs = _samples == 0
            ? wallMilliseconds
            : .25 * wallMilliseconds + .75 * _estimatedMs;
        _samples++;
        var frameBudgetMs = 1000d / framesPerSecond;
        if (_estimatedMs > frameBudgetMs * 1.18)
        {
            _healthyRun = 0;
            if (++_overBudgetRun >= 2)
                _slowWindows = Math.Min(4, _slowWindows + 1);
        }
        else if (_estimatedMs < frameBudgetMs * .80)
        {
            _overBudgetRun = 0;
            if (++_healthyRun >= 4)
            {
                _slowWindows = Math.Max(0, _slowWindows - 1);
                _healthyRun = 0;
            }
        }
        else
        {
            _overBudgetRun = 0;
            _healthyRun = 0;
        }
    }

    internal void ObserveMemory(double? ratio)
    {
        if (ratio is not { } value || !double.IsFinite(value) || value < 0)
        {
            _memoryHighRun = _memoryHealthyRun = 0;
            if (++_missingMemory >= 8) ResetMemory();
            return;
        }
        _missingMemory = 0;
        if (value >= .90)
        {
            _memoryHealthyRun = 0;
            if (++_memoryHighRun >= 3)
            {
                _memoryPressured = true;
                _memoryHighRun = 3;
            }
        }
        else if (value <= .75)
        {
            _memoryHighRun = 0;
            if (++_memoryHealthyRun >= 8)
            {
                _memoryPressured = false;
                _memoryHealthyRun = 8;
            }
        }
        else
            _memoryHighRun = _memoryHealthyRun = 0;
    }

    internal void ObserveBusy()
    {
        _healthyRun = 0;
        if (++_overBudgetRun >= 2)
            _slowWindows = Math.Min(4, _slowWindows + 1);
    }

    internal static int EffectiveSlowWindows(int audioDrops,
        int nativeRenderPressure) =>
        Math.Clamp(Math.Max(audioDrops, nativeRenderPressure), 0, 4);

    internal void ResetTiming()
    {
        _hasNativeTiming = false;
        _missingTiming = 0;
        _estimatedMs = 0;
        _samples = 0;
        _overBudgetRun = 0;
        _healthyRun = 0;
        _slowWindows = 0;
    }

    internal void ResetMemory()
    {
        _memoryHighRun = _memoryHealthyRun = _missingMemory = 0;
        _memoryPressured = false;
    }

    internal void Reset()
    {
        ResetTiming();
        ResetMemory();
    }
}
