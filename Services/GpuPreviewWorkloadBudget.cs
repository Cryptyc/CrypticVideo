namespace CrypticVideo.Services;

/// <summary>
/// Estimates actual native-compositor *wall time*, including thread-pool
/// scheduling, GPU shaders and D3D11VA. It intentionally does not claim
/// hardware GPU timestamp-query measurements. Only a safe quality boundary
/// may act on its recommendation; a live playback generation never resizes
/// textures or changes the audio clock.
/// </summary>
internal sealed class GpuPreviewWorkloadBudget
{
    private double _estimatedMs;
    private int _samples;
    private int _overBudgetRun;
    private int _healthyRun;

    internal double EstimatedRenderMs => _estimatedMs;
    internal int SlowWindows { get; private set; }
    internal int SampleCount => _samples;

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
                SlowWindows = Math.Min(4, SlowWindows + 1);
        }
        else if (_estimatedMs < frameBudgetMs * .80)
        {
            _overBudgetRun = 0;
            if (++_healthyRun >= 4)
            {
                SlowWindows = Math.Max(0, SlowWindows - 1);
                _healthyRun = 0;
            }
        }
        else
        {
            _overBudgetRun = 0;
            _healthyRun = 0;
        }
    }

    internal void ObserveBusy()
    {
        _healthyRun = 0;
        if (++_overBudgetRun >= 2)
            SlowWindows = Math.Min(4, SlowWindows + 1);
    }

    internal static int EffectiveSlowWindows(int audioDrops,
        int nativeRenderPressure) =>
        Math.Clamp(Math.Max(audioDrops, nativeRenderPressure), 0, 4);

    internal void Reset()
    {
        _estimatedMs = 0;
        _samples = 0;
        _overBudgetRun = 0;
        _healthyRun = 0;
        SlowWindows = 0;
    }
}
