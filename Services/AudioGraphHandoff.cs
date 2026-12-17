using System.Buffers.Binary;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>One graph's independently cancellable lookahead and immutable
/// processor snapshots. Disposing a graph is never done on the audio callback.</summary>
internal sealed class AudioGraphLease
{
    public RealtimeAudioOutputProvider Output { get; }
    public BufferedWaveProvider[] Buffers { get; }
    public RealtimeAudioMix? Managed { get; }
    public Vst3LiveControls? Plugins { get; }
    public CancellationTokenSource Cancel { get; }
    public Task Worker { get; }
    private readonly bool _ownsCancel;
    private readonly AudioGraphAdmission.Lease? _admission;
    private readonly object _retirementGate = new();
    private Task? _retirement;

    public AudioGraphLease(RealtimeAudioOutputProvider output, BufferedWaveProvider[] buffers,
        RealtimeAudioMix? managed, Vst3LiveControls? plugins, CancellationTokenSource cancel,
        Task worker, bool ownsCancel, AudioGraphAdmission.Lease? admission = null)
    {
        Output = output; Buffers = buffers; Managed = managed; Plugins = plugins;
        Cancel = cancel; Worker = worker; _ownsCancel = ownsCancel; _admission = admission;
    }

    public double QueueMs => Buffers.Min(b =>
        b.BufferedBytes * 1000d / b.WaveFormat.AverageBytesPerSecond);

    public Task RetireAsync()
    {
        // All retirement callers join the same teardown, not just the first.
        lock (_retirementGate) return _retirement ??= RetireCoreAsync();
    }

    private async Task RetireCoreAsync()
    {
        try
        {
            // A throwing cancellation callback must not skip worker
            // teardown or release admission while native producers run.
            try { await Cancel.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Audio graph cancellation", ex); }
            try { await Worker.ConfigureAwait(false); }
            catch (OperationCanceledException) when (Cancel.IsCancellationRequested) { }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Retired audio graph", ex); }
        }
        finally
        {
            if (_ownsCancel) Cancel.Dispose();
            _admission?.Dispose();
        }
    }

    public static (AudioGraphLease Lease, Task<bool[]> Primed) Start(RenderSequence sequence,
        double start, double end, CancellationToken parent,
        AudioGraphAdmission.Lease admission)
    {
        var hasPlugins = Vst3AudioPreparation.HasEffects(sequence);
        var mix = hasPlugins ? null : RealtimeAudioMix.TryCreate(sequence);
        if (mix is null && (hasPlugins ? !Vst3RealtimePreview.CanStream(sequence) :
            !Vst3RealtimePreview.CanStageReference(sequence)))
            throw new InvalidOperationException("Audio graph exceeds streaming admission.");
        var plugins = hasPlugins ? Vst3LiveControls.TryCreate(sequence) : null;
        var stems = mix?.Stems ?? new[] { sequence };
        var format = mix is null ? new WaveFormat(48000, 16, 2) :
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var buffers = stems.Select(_ => new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(4), DiscardOnBufferOverflow = false, ReadFully = false
        }).ToArray();
        var primed = stems.Select(_ => new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(parent);
        var meters = mix is null && AudioRoutingGraph.ActiveHere(sequence) ? new StreamBusMeters(sequence) : null;
        var managedStart = mix is null ? start : Vst3RealtimePreview.WarmStart(sequence, start);
        var output = new RealtimeAudioOutputProvider(buffers, mix, managedStart, end, meters);
        async Task Produce(int i)
        {
            try
            {
                if (mix is not null)
                    await Vst3RealtimePreview.ProduceFloatStemAsync(stems[i], managedStart, end,
                        buffers[i], primed[i], cancel.Token);
                else if (hasPlugins)
                    await Vst3RealtimePreview.ProduceAsync(sequence, start, end, buffers[0],
                        primed[0], cancel.Token, live: plugins, meters: meters);
                else
                    await Vst3RealtimePreview.ProduceReferenceAsync(sequence, start, end,
                        buffers[0], primed[0], false, cancel.Token, meters: meters);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch
            {
                cancel.Cancel();
                throw;
            }
            finally { primed[i].TrySetResult(false); }
        }
        var worker = Task.WhenAll(Enumerable.Range(0, stems.Length)
            .Select(i => Task.Run(() => Produce(i))));
        async Task<bool[]> PrimeAsync()
        {
            var ready = await Task.WhenAll(primed.Select(p => p.Task)).ConfigureAwait(false);
            if (mix is not null && ready.All(r => r))
                await output.PrimeHistoryAsync(managedStart, start, cancel.Token).ConfigureAwait(false);
            return ready;
        }
        var prime = PrimeAsync();
        return (new AudioGraphLease(output, buffers, mix, plugins, cancel,
            Task.WhenAll(worker, prime), true, admission), prime);
    }
}

/// <summary>Device-thread-only sample handoff. The candidate starts at the
/// exact absolute timeline sample at which it is introduced. The coordinator
/// publishes only fully primed graphs; no IPC, allocation, waits or process
/// cancellation occurs in Read.</summary>
internal sealed class AudioSwitchProvider : IWaveProvider
{
    internal const int FadeFrames = 240;
    private sealed record Pending(AudioGraphLease Lease, long Sample);
    private AudioGraphLease _active;
    private Pending? _pending;
    private AudioGraphLease? _retired;
    private readonly byte[] _scratch = new byte[512 * 4];
    private int _fade;
    private long _submitted, _previousUnderruns;
    private string? _failure;

    public AudioSwitchProvider(AudioGraphLease initial) => _active = initial;
    public WaveFormat WaveFormat { get; } = new(48000, 16, 2);
    public AudioGraphLease Active => Volatile.Read(ref _active);
    public long SubmittedFrames => Interlocked.Read(ref _submitted);
    public bool IsScheduled => Volatile.Read(ref _pending) is not null;
    public double QueueMs => Active.QueueMs;
    public long UnderrunFrames => Interlocked.Read(ref _previousUnderruns) +
        Active.Output.UnderrunFrames + (Volatile.Read(ref _pending)?.Lease.Output.UnderrunFrames ?? 0);
    public string? Failure
    {
        get
        {
            if (Volatile.Read(ref _failure) is { } failure) return failure;
            var candidate = Volatile.Read(ref _pending)?.Lease;
            var active = Active;
            return candidate?.Worker.Exception?.GetBaseException().Message ??
                active.Worker.Exception?.GetBaseException().Message;
        }
    }

    public bool TrySchedule(AudioGraphLease replacement, long sample, int guardFrames = 4800)
    {
        if (sample <= SubmittedFrames + guardFrames || IsScheduled ||
            Volatile.Read(ref _retired) is not null || Failure is not null) return false;
        return Interlocked.CompareExchange(ref _pending, new Pending(replacement, sample), null) is null;
    }

    public AudioGraphLease? TakeRetired() => Interlocked.Exchange(ref _retired, null);
    public AudioGraphLease? PendingLease => Volatile.Read(ref _pending)?.Lease;

    public int Read(byte[] buffer, int offset, int count)
    {
        var total = count / 4;
        var done = 0;
        while (done < total)
        {
            var active = Active;
            var pending = Volatile.Read(ref _pending);
            var position = SubmittedFrames;
            var n = total - done;
            if (pending is null || position < pending.Sample)
            {
                if (pending is not null) n = (int)Math.Min(n, pending.Sample - position);
                active.Output.Read(buffer, offset + done * 4, n * 4);
            }
            else if ((_fade == 0 && position > pending.Sample) ||
                Volatile.Read(ref _failure) is not null || pending.Lease.Worker.IsFaulted ||
                active.Worker.IsFaulted)
            {
                // Avoid touching Task.Exception on the endpoint thread.
                // Do not publish misaligned samples if an unusually large
                // endpoint read crossed the scheduling guard.
                Volatile.Write(ref _failure, "Audio graph handoff missed its deadline or a producer failed.");
                active.Output.Read(buffer, offset + done * 4, n * 4);
            }
            else
            {
                n = Math.Min(n, FadeFrames - _fade);
                var start = offset + done * 4;
                active.Output.Read(buffer, start, n * 4);
                pending.Lease.Output.Read(_scratch, 0, n * 4);
                for (var i = 0; i < n; i++)
                {
                    var gain = (_fade + i + 1) / (double)FadeFrames;
                    for (var channel = 0; channel < 2; channel++)
                    {
                        var index = i * 4 + channel * 2;
                        var a = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(start + index, 2));
                        var b = BinaryPrimitives.ReadInt16LittleEndian(_scratch.AsSpan(index, 2));
                        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(start + index, 2),
                            (short)Math.Clamp(Math.Round(a + (b - a) * gain), short.MinValue, short.MaxValue));
                    }
                }
                _fade += n;
                if (_fade == FadeFrames)
                {
                    Interlocked.Add(ref _previousUnderruns, active.Output.UnderrunFrames);
                    Volatile.Write(ref _active, pending.Lease);
                    Volatile.Write(ref _retired, active);
                    Volatile.Write(ref _pending, null);
                    _fade = 0;
                }
            }
            done += n;
            Interlocked.Add(ref _submitted, n);
        }
        if (count % 4 != 0) Array.Clear(buffer, offset + total * 4, count % 4);
        return count;
    }
}

/// <summary>Coalesces edits and primes at most one replacement graph at a
/// time. A failed prime is retried once with more lead; if it still cannot
/// meet the deadline, the UI uses its ordinary bounded restart path.</summary>
internal sealed class AudioGraphHandoff : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancel;
    private readonly AudioSwitchProvider _switch;
    private readonly double _origin, _end, _fps;
    private readonly Action<string> _failed;
    private RenderSequence? _requested;
    private Task? _worker;
    private Task? _disposal;
    private bool _running;
    private bool _disposed;
    private string? _failure;

    public AudioGraphHandoff(AudioGraphLease initial, double origin, double end, double fps,
        CancellationToken token, Action<string> failed)
    {
        _switch = new AudioSwitchProvider(initial);
        _origin = origin; _end = end; _fps = fps; _failed = failed;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
    }
    public IWaveProvider Provider => _switch;
    internal BusPeak[]? ReadBusPeaks() => _switch.Active.Output.ReadBusPeaks();
    internal void PublishPerformance() => _switch.Active.Output.PublishPerformance();
    public double QueueMs => _switch.QueueMs;
    public long UnderrunFrames => _switch.UnderrunFrames;
    internal const string RestartPrefix = "Audio graph restart required: ";
    internal static bool RequiresRestart(string message) => message.StartsWith(RestartPrefix, StringComparison.Ordinal);
    public string? Failure => Volatile.Read(ref _failure) ??
        (_switch.Failure is { } error ? RestartPrefix + error : null);

    public bool TryUpdateManaged(RenderSequence sequence)
    {
        lock (_gate)
        {
            if (_disposed || _running || _cancel.IsCancellationRequested || _switch.Active.Managed is not { } current)
                return false;
            var next = RealtimeAudioMix.TryCreate(sequence);
            if (next is null || !current.CompatibleWith(next)) return false;
            current.Publish(next.Parameters);
            return true;
        }
    }

    public bool TryUpdatePlugins(RenderSequence sequence)
    {
        lock (_gate)
        {
            if (_disposed || _running || _cancel.IsCancellationRequested || _switch.Active.Plugins is not { } current)
                return false;
            var next = Vst3LiveControls.TryCreate(sequence);
            if (next is null || !current.CompatibleWith(next)) return false;
            current.Publish(next);
            return true;
        }
    }

    public bool TryQueue(RenderSequence sequence)
    {
        if (sequence.DurationSeconds != _end || sequence.FramesPerSecond != _fps ||
            _end - _origin - _switch.SubmittedFrames / 48000d < 1.5 ||
            (Vst3AudioPreparation.HasEffects(sequence) && !Vst3RealtimePreview.CanStream(sequence)) ||
            (!Vst3AudioPreparation.HasEffects(sequence) && RealtimeAudioMix.TryCreate(sequence) is null &&
                !Vst3RealtimePreview.CanStageReference(sequence)))
            return false;
        lock (_gate)
        {
            if (_disposed || _cancel.IsCancellationRequested || Failure is not null) return false;
            _requested = sequence;
            if (!_running)
            {
                _running = true;
                _worker = Task.Run(WorkAsync);
            }
            return true;
        }
    }

    private async Task WorkAsync()
    {
        var token = _cancel.Token;
        try
        {
            while (true)
            {
                RenderSequence next;
                lock (_gate)
                {
                    if (_requested is not { } request) return;
                    next = request;
                    _requested = null;
                }

                var scheduled = false;
                for (var attempt = 0; attempt < 2 && !scheduled; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    var lead = attempt == 0 ? 1.25 : 2.5;
                    var time = Math.Ceiling((_origin + _switch.SubmittedFrames / 48000d + lead) * _fps) / _fps;
                    if (time + AudioSwitchProvider.FadeFrames / 48000d >= _end) break;
                    var sample = LoopPcmProvider.Frames(_origin, time);
                    var hasPlugins = Vst3AudioPreparation.HasEffects(next);
                    var cost = AudioGraphAdmission.Estimate(next,
                        hasPlugins ? null : RealtimeAudioMix.TryCreate(next), hasPlugins, !hasPlugins);
                    var admission = AudioGraphAdmission.Shared.TryAcquireReplacement(cost,
                        AudioGraphAdmission.SpeculativePressure());
                    if (admission is null)
                        throw new InvalidOperationException("Replacement audio graph exceeds concurrent resource budget.");
                    (AudioGraphLease Lease, Task<bool[]> Primed) candidate;
                    try { candidate = AudioGraphLease.Start(next, time, _end, token, admission); }
                    catch { admission.Dispose(); throw; }
                    try
                    {
                        bool[] ready;
                        try { ready = await candidate.Primed.WaitAsync(TimeSpan.FromSeconds(lead - .15), token); }
                        catch (TimeoutException) { continue; }
                        if (!ready.All(r => r) || candidate.Lease.Worker.IsFaulted) continue;
                        // Slider moves during prebuffering supersede the
                        // speculative graph before it can become audible.
                        lock (_gate)
                            if (_requested is not null) break;
                        scheduled = _switch.TrySchedule(candidate.Lease, sample);
                        if (!scheduled) continue;
                        while (_switch.IsScheduled)
                        {
                            token.ThrowIfCancellationRequested();
                            if (_switch.Failure is { } error) throw new InvalidOperationException(error);
                            await Task.Delay(5, token);
                        }
                        if (_switch.TakeRetired() is { } retired) await retired.RetireAsync();
                        RendererProfiler.Observe("Audio graph handoff", 1);
                    }
                    finally
                    {
                        if (!scheduled) await candidate.Lease.RetireAsync();
                    }
                }
                if (!scheduled)
                {
                    lock (_gate)
                        if (_requested is not null) continue;
                    throw new InvalidOperationException("Replacement could not prime before its sample boundary.");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Speculative graph rejection is not an active playback fault.
            // The UI restarts the latest snapshot at its presented playhead.
            var message = RestartPrefix + ex.Message;
            Volatile.Write(ref _failure, message);
            if (!token.IsCancellationRequested) _failed(message);
        }
        finally
        {
            lock (_gate)
            {
                // An edit can arrive after the empty-queue check but before
                // this worker exits. Keep ownership until this atomic exit
                // and start exactly one successor if necessary.
                if (_requested is not null && !token.IsCancellationRequested && Failure is null)
                    _worker = Task.Run(WorkAsync);
                else
                    _running = false;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is not null) return new ValueTask(_disposal);
            _disposed = true;
            _requested = null;
            var work = _worker;
            // Do not run cleanup inline under the coordinator gate.
            _disposal = Task.Run(() => DisposeCoreAsync(work));
            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeCoreAsync(Task? work)
    {
        try
        {
            try { await _cancel.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Audio handoff cancellation", ex); }
            if (work is not null) await work.ConfigureAwait(false);
        }
        finally
        {
            if (_switch.TakeRetired() is { } retired) await retired.RetireAsync();
            if (_switch.PendingLease is { } pending) await pending.RetireAsync();
            await _switch.Active.RetireAsync();
            _cancel.Dispose();
        }
    }
}
