using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Application-wide admission for persistent audio graphs. A graph
/// owns all its decoder/filter/plugin workers as one lease; nested stages
/// must never wait for a second lease while holding the first. Initial
/// playback has priority over speculative replacement graphs. No device
/// callback or UI thread waits here. Cost is a conservative process/PCM
/// estimate, not a claim of measured CPU utilisation.</summary>
internal sealed class AudioGraphAdmission
{
    internal static AudioGraphAdmission Shared { get; } =
        new(Math.Clamp(Environment.ProcessorCount * 3, 12, 48));
    private readonly object _gate = new();
    private static long _lastInteractiveStamp;

    /// <summary>Keep the finite-helper scheduler informed of persistent
    /// playback without taking a finite job lease or waiting on its queue.
    /// The independent audio bound remains in effect.</summary>
    internal static void ObservePlayback()
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastInteractiveStamp);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds < 250)
            return;
        if (Interlocked.CompareExchange(ref _lastInteractiveStamp, now, previous) == previous)
            GlobalResourceManager.Shared.ObserveInteractive();
    }

    internal static bool SpeculativePressure()
    {
        if (AdaptivePreviewPolicy.HighMemoryPressure()) return true;
        var host = GlobalResourceManager.Shared.GetSnapshot();
        if (host.CpuInUse >= host.CpuLimit || host.DiskInUse >= host.DiskLimit)
            return true;
        return false;
    }
    private readonly int _budget;
    private int _graphs, _cost, _primaries;
    private TaskCompletionSource<bool> _changed = NewSignal();
    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal AudioGraphAdmission(int budget) => _budget = Math.Max(1, budget);
    internal (int Graphs, int Cost, int WaitingPrimary) Snapshot
    { get { lock (_gate) return (_graphs, _cost, _primaries); } }

    internal static int Estimate(RenderSequence sequence, RealtimeAudioMix? managed,
        bool streamPlugins, bool reference, bool surround = false)
    {
        if (managed is not null)
            return Math.Max(1, managed.Stems.Sum(s => 2 +
                (s.AudioTracks![s.Clips[0].TrackIndex].NoiseReductionEnabled ? 1 : 0)));
        if (!streamPlugins && !reference) return 3;
        int Visit(RenderSequence s, int depth, bool bedOutput)
        {
            if (depth > 4) return 48;
            var audible = TimelinePreviewGraph.ForAudio(s);
            var tracks = audible.Clips.Select(x => x.TrackIndex).Distinct().Count();
            var cost = 3 + 3 * tracks;
            if (AudioRoutingGraph.ActiveHere(s))
                cost += 2 * (s.MasterAudio?.Buses?.Ids().Count() ?? 4) +
                    (s.AudioTracks?.Sum(t => t.Routing?.Sends().Count() ?? 0) ?? 0);
            if (bedOutput)
                cost += 2 * tracks + NativeSurroundRouting.BedBuses(s).Count * 2 +
                    (s.AudioTracks?.Sum(t => t.Routing?.Sends().Count() ?? 0) ?? 0);
            if (!streamPlugins) return cost;
            foreach (var clip in audible.Clips)
            {
                if (Vst3EffectRules.Active(clip.Vst3Effects).Count != 0) cost += 3;
                if (clip.NestedSequence is { } child && Vst3AudioPreparation.HasEffects(child))
                    cost += 2 + Visit(child, depth + 1, bedOutput && NativeSurroundRouting.IsTrack(s, clip.TrackIndex));
            }
            cost += 2 * (s.AudioTracks?.Count(a =>
                Vst3EffectRules.Active(a.Vst3Effects).Count != 0) ?? 0);
            if (Vst3EffectRules.Active(s.MasterAudio?.Vst3Effects).Count != 0) cost += 2;
            if (s.MasterAudio?.Buses is { } bank)
                cost += 3 * bank.Ids().Count(id => Vst3EffectRules.Active(bank.Get(id).Vst3Effects).Count > 0);
            return Math.Min(cost, 256);
        }
        return Visit(sequence, 0, surround);
    }

    internal bool CanFitPrimary(int cost) => cost > 0 && cost <= _budget;
    private bool Fits(int cost) => _graphs < 2 && cost <= _budget - _cost;
    private Lease Add(int cost)
    {
        _graphs++; _cost += cost;
        return new Lease(this, cost);
    }

    internal async Task<Lease> AcquirePrimaryAsync(int cost, CancellationToken token)
    {
        cost = Math.Max(1, cost);
        if (!CanFitPrimary(cost)) throw new InvalidOperationException("Audio graph exceeds hardware resource budget.");
        lock (_gate) _primaries++;
        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (Fits(cost)) return Add(cost);
                    changed = _changed.Task;
                }
                await changed.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally { lock (_gate) _primaries--; }
    }

    internal Lease? TryAcquireReplacement(int cost, bool pressure)
    {
        cost = Math.Max(1, cost);
        lock (_gate)
            return !pressure && _primaries == 0 && _graphs > 0 && Fits(cost) ? Add(cost) : null;
    }

    private void Release(int cost)
    {
        lock (_gate)
        {
            _graphs--; _cost -= cost;
            var prior = _changed; _changed = NewSignal(); prior.TrySetResult(true);
        }
    }

    internal sealed class Lease : IDisposable
    {
        private AudioGraphAdmission? _owner;
        private readonly int _cost;
        internal Lease(AudioGraphAdmission owner, int cost) { _owner = owner; _cost = cost; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_cost);
    }
}
