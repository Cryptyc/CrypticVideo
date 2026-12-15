using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>UI-thread trace of requested frames and actual submission events.
/// Superseded requests are not failures. A wrong/current-plan or obsolete
/// submission after a new target is a failure, including after final settle.</summary>
internal sealed class ScrubAcceptanceTrace
{
    internal sealed record Sample(long Frame, double DispatchMs, double? FirstSubmissionMs,
        string? Backend, bool DecoderBusy, int MediaJobs, bool HostPressure, bool GpuPressure);
    internal sealed record Report(string Name, int CadenceMs, int Requests, int Completed,
        int Superseded, int StaleSubmissions, int ObsoleteRevisionSubmissions,
        bool FinalCompleted, double? FinalLatencyMs, long? FinalRequestedFrame,
        long? LastSubmittedFrame, int DecoderBusyRequests, int MediaContentionRequests,
        int HostPressureRequests, int GpuPressureRequests, double? P95SubmissionMs,
        double? P95DispatchIntervalMs, bool Passed, IReadOnlyList<Sample> Samples);
    private readonly string _name;
    private readonly int _cadence;
    private readonly Func<long> _clock;
    private readonly long _start;
    private readonly List<Sample> _samples = new();
    private int _stale, _obsolete;
    private long? _lastSubmitted;
    private bool _lastSubmissionCurrent;
    internal ScrubAcceptanceTrace(string name, int cadence, Func<long>? clock = null)
    {
        _name = name;
        _cadence = cadence;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _start = _clock();
    }

    private double Now() => Stopwatch.GetElapsedTime(_start, _clock()).TotalMilliseconds;
    internal bool LatestCompleted => _samples.Count > 0 && _samples[^1].FirstSubmissionMs.HasValue &&
        _lastSubmissionCurrent && _lastSubmitted == _samples[^1].Frame;

    internal void Request(long frame, bool decoderBusy, int mediaJobs, bool hostPressure, bool gpuPressure)
    {
        _samples.Add(new(frame, Now(), null, null, decoderBusy, mediaJobs, hostPressure, gpuPressure));
    }

    internal void Submitted(long frame, string backend, bool current)
    {
        if (_samples.Count == 0) return;
        _lastSubmitted = frame;
        _lastSubmissionCurrent = current;
        if (!current) { _obsolete++; return; }
        var sample = _samples[^1];
        if (sample.Frame != frame) { _stale++; return; }
        if (!sample.FirstSubmissionMs.HasValue)
            _samples[^1] = sample with { FirstSubmissionMs = Math.Max(0, Now() - sample.DispatchMs), Backend = backend };
    }

    private static double? P95(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        return sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * .95) - 1];
    }

    internal Report Snapshot()
    {
        var completed = _samples.Count(s => s.FirstSubmissionMs.HasValue);
        var final = _samples.LastOrDefault();
        var passed = _samples.Count > 1 && LatestCompleted && _stale == 0 && _obsolete == 0;
        return new(_name, _cadence, _samples.Count, completed,
            _samples.Take(Math.Max(0, _samples.Count - 1)).Count(s => !s.FirstSubmissionMs.HasValue),
            _stale, _obsolete, LatestCompleted, final?.FirstSubmissionMs, final?.Frame, _lastSubmitted,
            _samples.Count(s => s.DecoderBusy), _samples.Count(s => s.MediaJobs > 0),
            _samples.Count(s => s.HostPressure), _samples.Count(s => s.GpuPressure),
            P95(_samples.Where(s => s.FirstSubmissionMs.HasValue).Select(s => s.FirstSubmissionMs!.Value)),
            P95(_samples.Skip(1).Select((s,i) => s.DispatchMs - _samples[i].DispatchMs)),
            passed, _samples.ToArray());
    }
}
