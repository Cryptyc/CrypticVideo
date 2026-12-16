using System.Buffers.Binary;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Persistent per-track FFmpeg stems with a managed, sample-clocked
/// output mixer. The compatibility graph remains authoritative for master
/// integrated loudness, spectral NR and plug-in hosting. The managed
/// preview path provides bounded live EQ, compression, ducking and limiting.</summary>
internal sealed class RealtimeAudioMix
{
    public const int Rate = 48000;
    // Bound decoder fanout and PCM memory; graph admission still controls concurrent graphs.
    internal const int MaxStems = 24;
    internal sealed record MixParameters(AudioTrackSettings[] Strips, double MasterGain,
        bool AnySolo, RealtimeAudioDsp.Strip[] Dsp, bool LimiterEnabled, double LimiterCeiling,
        int DuckTarget, int DuckDetector, RealtimeBusPlan? Routing = null);
    private MixParameters _parameters;
    private readonly string _identity;
    private readonly int[] _tracks;
    private readonly double _automationStart;

    public RenderSequence[] Stems { get; }
    public MixParameters Parameters => Volatile.Read(ref _parameters);
    public double AutomationStart => _automationStart;

    private RealtimeAudioMix(RenderSequence[] stems, int[] tracks,
        MixParameters parameters, string identity, double automationStart)
    {
        Stems = stems;
        _tracks = tracks;
        _parameters = parameters;
        _identity = identity;
        _automationStart = automationStart;
    }

    public static RealtimeAudioMix? TryCreate(RenderSequence sequence)
    {
        var master = sequence.MasterAudio ?? new MasterAudioSettings();
        var strips = sequence.AudioTracks;
        // Spectral denoise and integrated EBU normalization keep the exact
        // FFmpeg reference rather than silently substituting unrelated DSP.
        if (master.LoudnessNormalizeEnabled || strips is null ||
            strips.Any(s => s.NoiseReductionEnabled && s.Routing is { ChannelMapping: not MixerChannelMapping.Stereo }) ||
            Vst3AudioPreparation.HasEffects(sequence))
            return null;

        // Keep every audio-bearing bus decoded, including muted/non-solo
        // buses: unmuting is an atomic control change, never a decoder seek.
        var neutral = sequence with
        {
            AudioTracks = strips.Select(s => s with
            {
                Mute = false, Solo = false, GainDb = 0, Pan = 0,
                GainAutomation = null, PanAutomation = null,
                EqLowDb = 0, EqMidDb = 0, EqHighDb = 0, CompressorEnabled = false,
                CompressorThresholdDb = -18, CompressorRatio = 4,
                DuckingEnabled = false, Routing = null
            }).ToArray(),
            MasterAudio = new MasterAudioSettings(LimiterEnabled: false)
        };
        var audible = TimelinePreviewGraph.ForAudio(neutral);
        var tracks = audible.Clips.Select(c => c.TrackIndex).Distinct().Order().ToArray();
        if (tracks.Length == 0 || tracks.Length > MaxStems ||
            tracks.Any(t => t < 0 || t >= strips.Count))
            return null;
        var stems = tracks.Select(t => audible with
        {
            Clips = audible.Clips.Where(c => c.TrackIndex == t).ToArray()
        }).ToArray();
        var selected = tracks.Select(t => strips[t] with
        {
            GainAutomation = strips[t].GainAutomation?.ToArray(),
            PanAutomation = strips[t].PanAutomation?.ToArray()
        }).ToArray();
        var solo = strips.Any(s => s.Solo);
        var audioStart = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
        bool Audible(int i) => !selected[i].Mute && (!solo || selected[i].Solo);
        var duckTarget = Enumerable.Range(0, tracks.Length)
            .FirstOrDefault(i => tracks[i] >= audioStart && selected[i].DuckingEnabled && Audible(i), -1);
        var detectorTrack = duckTarget < 0 ? -1 : AudioRoutingGraph.Detector(sequence,
            tracks[duckTarget], tracks.Where((_, i) => Audible(i)));
        var detector = Array.IndexOf(tracks, detectorTrack);
        var routing = AudioRoutingGraph.ActiveHere(sequence) ? new RealtimeBusPlan(sequence, tracks) : null;
        var parameters = new MixParameters(selected, RealtimeAudioDsp.Linear(master.GainDb),
            solo, selected.Select(RealtimeAudioDsp.Strip.From).ToArray(), master.LimiterEnabled,
            RealtimeAudioDsp.Linear(master.LimiterCeilingDb), duckTarget, detector, routing);
        return new RealtimeAudioMix(stems, tracks, parameters,
            PlaybackAudioIdentity.Of(neutral), sequence.AudioAutomationStart);
    }

    public bool CompatibleWith(RealtimeAudioMix other) =>
        _automationStart == other._automationStart &&
        _tracks.SequenceEqual(other._tracks) &&
        Parameters.Routing?.Topology == other.Parameters.Routing?.Topology &&
        string.Equals(_identity, other._identity, StringComparison.Ordinal);

    public void Publish(MixParameters parameters) => Volatile.Write(ref _parameters, parameters);

    // One long-lived process when the remaining graph is small and its
    // delayed inputs start nearby. Crowded/nested graphs keep the bounded
    // compatibility windows, avoiding enormous adelay buffers or input fanout.
    public static double WindowSeconds(RenderSequence sequence, double position, double end)
    {
        var remaining = end - position;
        var audio = TimelinePreviewGraph.ForAudio(sequence).Clips
            .Where(c => c.Start < end && c.Start + c.Duration > position).ToArray();
        if (audio.Length <= 4 && audio.All(c => c.NestedSequence is null &&
            c.Start <= position + 10))
            return remaining;
        var fps = sequence.FramesPerSecond;
        var frames = Math.Max(1, Math.Floor(TimelinePreviewGraph.WindowSeconds * fps));
        var window = Math.Min(remaining, frames / fps);
        // Avoid creating a final fractional-frame window that Slice rejects.
        return remaining - window < .25 / fps ? remaining : window;
    }

    // Binary search avoids scanning hundreds of automation keys per sample.
    internal static double ValueAt(IReadOnlyList<AudioAutomationPoint>? points,
        double time, double fallback)
    {
        if (points is not { Count: > 0 }) return fallback;
        if (time <= points[0].Time) return points[0].Value;
        if (time >= points[^1].Time) return points[^1].Value;
        var low = 0;
        var high = points.Count - 1;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (points[mid].Time <= time) low = mid;
            else high = mid;
        }
        var a = points[low];
        var b = points[high];
        return a.Value + (b.Value - a.Value) * (time - a.Time) / (b.Time - a.Time);
    }
}

/// <summary>Reads aligned PCM frames from bounded producer buffers. All
/// real-time controls are evaluated at the sample being delivered, not at
/// the FFmpeg lookahead cursor. Never blocks or launches processes in Read.</summary>
internal sealed class RealtimeAudioOutputProvider : IWaveProvider
{
    private const int BlockFrames = 512;
    private const int RampFrames = 240; // five milliseconds at 48 kHz
    private readonly BufferedWaveProvider[] _buffers;
    private readonly RealtimeAudioMix? _mix;
    private readonly long _length;
    private readonly double _origin;
    private readonly byte[] _scratch = new byte[BlockFrames * 8];
     private readonly double[][] _trackSamples;
    private readonly RealtimeAudioDsp.Channel[] _dsp;
    private readonly double[][] _preSamples;
    private readonly RealtimeBusMixer? _busMixer;
    private readonly double[] _gate, _gateFrom;
    private readonly StreamBusMeters? _streamMeters;
    internal BusPeak[]? ReadBusPeaks() => _busMixer?.ReadPeaks() ?? _streamMeters?.Read();
    private readonly RealtimeAudioDsp.Duck _duck = new();
    private readonly RealtimeAudioDsp.LookaheadLimiter _lookahead = new();
    private bool _usingLookahead;
    private long _delivered;
    private readonly double[] _lastLeft, _lastRight, _fromLeft, _fromRight;
    private RealtimeAudioMix.MixParameters? _previous;
    private int _ramp;
    private double _lastMaster = 1, _fromMaster = 1;
    private long _position, _underruns;

    public WaveFormat WaveFormat { get; }
    public long UnderrunFrames => Interlocked.Read(ref _underruns);
    private long _stripTicks, _masterTicks, _profileFrames, _profileBlocks;

    // Drain timings from the video/telemetry thread. The callback never
    // touches the profiler's dictionaries, locks or sample queues.
    internal void PublishPerformance()
    {
        var frames = Interlocked.Exchange(ref _profileFrames, 0);
        var blocks = Interlocked.Exchange(ref _profileBlocks, 0);
        var strips = Interlocked.Exchange(ref _stripTicks, 0);
        var master = Interlocked.Exchange(ref _masterTicks, 0);
        if (frames <= 0 || blocks <= 0) return;
        var ms = 1000d / System.Diagnostics.Stopwatch.Frequency;
        RendererProfiler.Observe("Audio track DSP ms per block", strips * ms / blocks);
        RendererProfiler.Observe("Audio routing/master DSP ms per block", master * ms / blocks);
        RendererProfiler.Observe("Audio managed processing ms per second of PCM", (strips + master) * ms * RealtimeAudioMix.Rate / frames);
    }

    public RealtimeAudioOutputProvider(BufferedWaveProvider[] buffers,
        RealtimeAudioMix? mix, double origin, double end, StreamBusMeters? streamMeters = null)
    {
        _buffers = buffers;
        _mix = mix;
        WaveFormat = mix is null ? buffers[0].WaveFormat : new WaveFormat(RealtimeAudioMix.Rate, 16, 2);
        _streamMeters = streamMeters;
        _origin = origin + (mix?.AutomationStart ?? 0);
        _length = Math.Max(0, (long)Math.Round(end * RealtimeAudioMix.Rate) -
            (long)Math.Round(origin * RealtimeAudioMix.Rate));
        _lastLeft = new double[buffers.Length];
        _lastRight = new double[buffers.Length];
        _fromLeft = new double[buffers.Length];
        _fromRight = new double[buffers.Length];
        _trackSamples = buffers.Select(_ => new double[BlockFrames * 2]).ToArray();
        _dsp = buffers.Select(_ => new RealtimeAudioDsp.Channel()).ToArray();
        _preSamples = buffers.Select(_ => new double[BlockFrames * 2]).ToArray();
        _gate = new double[buffers.Length]; _gateFrom = new double[buffers.Length];
        if (mix?.Parameters.Routing is { } routing) _busMixer = new RealtimeBusMixer(routing);
    }

    /// <summary>Consume a bounded preceding programme before publication to
    /// the device. The producer supplies real history, not synthetic silence.
    /// Include limiter lookahead so no hidden sample is lost at the seek.
    /// Only call once, before handing ownership to the output callback.</summary>
    internal async Task PrimeHistoryAsync(double start, double presentation,
        CancellationToken token)
    {
        var frames = Math.Max(0, (long)Math.Round(presentation * RealtimeAudioMix.Rate) -
            (long)Math.Round(start * RealtimeAudioMix.Rate));
        if (_mix is null || frames == 0) return;
        if (_position != 0 || _delivered != 0 || frames > _length)
            throw new InvalidOperationException("Invalid managed audio history range.");
        var scratch = new byte[BlockFrames * 4];
        while (frames > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(BlockFrames, frames);
            // A live edit can enable the limiter before Read captures the
            // next parameters. Reserve worst-case lookahead before reading.
            var lookahead = RealtimeAudioDsp.LookaheadLimiter.Frames;
            var needed = Math.Max(0, Math.Min(_length, _delivered + count + lookahead) - _position);
            await WaitForFramesAsync(needed, token).ConfigureAwait(false);
            Read(scratch, 0, count * 4);
            if (UnderrunFrames != 0) throw new IOException("Managed audio history underrun.");
            frames -= count;
        }
        // Ensure there is an audible prime after discarded history, not
        // merely a prime from samples which have already been consumed.
        var remaining = Math.Max(0, _length - _position);
        var prime = Math.Min(remaining, RealtimeAudioMix.Rate / 5);
        await WaitForFramesAsync(prime, token).ConfigureAwait(false);
    }

    // Full-history seeks can legitimately take minutes, but no stalled
    // producer may retain a generation forever. Bound each progress wait.
    private async Task WaitForFramesAsync(long frames, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_buffers.Any(b => b.BufferedBytes < frames * 8))
        {
            token.ThrowIfCancellationRequested();
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > 30)
                throw new TimeoutException("Audio history decoder stopped supplying PCM.");
            await Task.Delay(5, token).ConfigureAwait(false);
        }
    }

    private static void WriteSample(byte[] output, int offset, double value)
    {
        value = double.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(offset, 2),
            (short)Math.Clamp(Math.Round(value * 32768), short.MinValue, short.MaxValue));
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        // Output APIs request complete stereo frames. Zero any trailing bytes
        // and the device's final partial buffer, without counting an underrun.
        Array.Clear(buffer, offset, count);
        var frameBytes = WaveFormat.BlockAlign;
        var frames = (int)Math.Min(count / (long)frameBytes, Math.Max(0, _length - (_mix is null ? _position : _delivered)));
        if (frames == 0) return count;
        if (_mix is null)
        {
            var bytes = _buffers[0].Read(buffer, offset, frames * frameBytes);
            if (bytes < frames * frameBytes) Interlocked.Add(ref _underruns, frames - bytes / frameBytes);
            _position += frames;
            return count;
        }

        var parameters = _mix.Parameters;
        if (parameters.LimiterEnabled) _usingLookahead = true;
        // Once enabled, keep the fixed lookahead until the graph retires.
        // Bypassing the limiter does not discard already-rendered samples.
        // Consume future PCM only as needed, then flush the tail with zeros.
        var inputFrames = (int)Math.Max(0, Math.Min(_length,
            _delivered + frames + (_usingLookahead ? RealtimeAudioDsp.LookaheadLimiter.Frames : 0)) - _position);
        var written = 0;
        void Emit(double left, double right)
        {
            if (_usingLookahead && !_lookahead.Push(left, right,
                    parameters.LimiterEnabled, parameters.LimiterCeiling, out left, out right)) return;
            if (written >= frames) throw new InvalidOperationException("Audio limiter emitted excess frames.");
            WriteSample(buffer, offset + written * 4, left);
            WriteSample(buffer, offset + written * 4 + 2, right);
            written++;
        }
        if (_previous is not null && !ReferenceEquals(_previous, parameters))
        {
            Array.Copy(_lastLeft, _fromLeft, _lastLeft.Length);
            Array.Copy(_lastRight, _fromRight, _lastRight.Length);
            _fromMaster = _lastMaster;
            Array.Copy(_gate, _gateFrom, _gate.Length);
            _ramp = RampFrames;
            if (_previous.DuckTarget != parameters.DuckTarget ||
                _previous.DuckDetector != parameters.DuckDetector) _duck.Reset();
        }
        _previous = parameters;
        if (parameters.Routing is { } routing) _busMixer!.Publish(routing);
        for (var track = 0; track < _dsp.Length; track++) _dsp[track].Set(parameters.Dsp[track]);
        var profile = RendererProfiler.Enabled;
        long stripTicks = 0, masterTicks = 0, blocks = 0;
        for (var done = 0; done < inputFrames;)
        {
            var n = Math.Min(BlockFrames, inputFrames - done);
            var stamp = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
             for (var track = 0; track < _buffers.Length; track++)
            {
                var read = _buffers[track].Read(_scratch, 0, n * 8);
                if (read < n * 8) Interlocked.Add(ref _underruns, n - read / 8);
                var strip = parameters.Strips[track];
                var active = !strip.Mute && (!parameters.AnySolo || strip.Solo);
                var staticGain = active ? Math.Pow(10, strip.GainDb / 20) : 0;
                var trackSamples = _trackSamples[track];
                var staticPan = Math.Clamp(strip.Pan, -1, 1);
                var panAutomated = strip.PanAutomation is { Count: > 0 };
                var gainAutomated = active && strip.GainAutomation is { Count: > 0 };
                var staticLeft = Math.Cos(Math.Max(0, staticPan) * Math.PI / 2);
                var staticRight = Math.Cos(Math.Max(0, -staticPan) * Math.PI / 2);
                var gainCursor = new AudioAutomationCursor(strip.GainAutomation, strip.GainDb);
                var panCursor = new AudioAutomationCursor(strip.PanAutomation, staticPan);
                for (var i = 0; i < n; i++)
                {
                    var time = gainAutomated || panAutomated
                        ? _origin + (_position + done + i) / (double)RealtimeAudioMix.Rate : 0;
                    var gain = gainAutomated
                        ? Math.Pow(10, gainCursor.At(time) / 20)
                        : staticGain;
                    var left = gain * staticLeft;
                    var right = gain * staticRight;
                    if (panAutomated)
                    {
                        var pan = Math.Clamp(panCursor.At(time), -1, 1);
                        left = gain * Math.Cos(Math.Max(0, pan) * Math.PI / 2);
                        right = gain * Math.Cos(Math.Max(0, -pan) * Math.PI / 2);
                    }
                    if (_ramp > i)
                    {
                        var t = (RampFrames - _ramp + i + 1) / (double)RampFrames;
                        left = _fromLeft[track] + (left - _fromLeft[track]) * t;
                        right = _fromRight[track] + (right - _fromRight[track]) * t;
                    }
                    _lastLeft[track] = left;
                    _lastRight[track] = right;
                    double l = 0, r = 0;
                    if (i * 8 + 8 <= read)
                    {
                        var sl = BinaryPrimitives.ReadSingleLittleEndian(_scratch.AsSpan(i * 8, 4));
                        var sr = BinaryPrimitives.ReadSingleLittleEndian(_scratch.AsSpan(i * 8 + 4, 4));
                        l = float.IsFinite(sl) ? sl : 0;
                        r = float.IsFinite(sr) ? sr : 0;
                    }
                    if (parameters.Routing is { } plan)
                        RealtimeBusMixer.Map(plan.Tracks[track].Mapping, ref l, ref r);
                    _dsp[track].Process(ref l, ref r);
                    var gate = active ? 1d : 0d;
                    if (_ramp > i) gate = _gateFrom[track] + (gate - _gateFrom[track]) *
                        (RampFrames - _ramp + i + 1) / RampFrames;
                    _gate[track] = gate;
                    _preSamples[track][i * 2] = l * gate;
                    _preSamples[track][i * 2 + 1] = r * gate;
                    trackSamples[i * 2] = l * left;
                    trackSamples[i * 2 + 1] = r * right;
                }
            }
            if (profile)
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                stripTicks += now - stamp;
                stamp = now;
            }
            for (var i = 0; i < n; i++)
            {
                var duckGain = 1d;
                if (parameters.DuckTarget >= 0 && parameters.DuckDetector >= 0)
                {
                    var side = _trackSamples[parameters.DuckDetector];
                    duckGain = _duck.Process(side[i * 2], side[i * 2 + 1],
                        parameters.Dsp[parameters.DuckTarget]);
                }
                double left = 0, right = 0;
                _busMixer?.BeginFrame();
                for (var track = 0; track < _trackSamples.Length; track++)
                {
                    var gain = track == parameters.DuckTarget ? duckGain : 1;
                    var l = _trackSamples[track][i * 2] * gain;
                    var r = _trackSamples[track][i * 2 + 1] * gain;
                    if (_busMixer is null) { left += l; right += r; }
                    else _busMixer.Track(track, _preSamples[track][i * 2],
                        _preSamples[track][i * 2 + 1], l, r);
                }
                if (_busMixer is not null) (left, right) = _busMixer.FinishFrame();
                // The master fader is after ducking and before the limiter.
                var masterGain = parameters.MasterGain;
                if (_ramp > i) masterGain = _fromMaster + (masterGain - _fromMaster) *
                    (RampFrames - _ramp + i + 1) / RampFrames;
                _lastMaster = masterGain;
                left *= masterGain;
                right *= masterGain;
                Emit(left, right);
            }
            if (profile)
            {
                masterTicks += System.Diagnostics.Stopwatch.GetTimestamp() - stamp;
                blocks++;
            }
            _ramp = Math.Max(0, _ramp - n);
            done += n;
        }
        if (profile && blocks != 0)
        {
            Interlocked.Add(ref _stripTicks, stripTicks);
            Interlocked.Add(ref _masterTicks, masterTicks);
            Interlocked.Add(ref _profileBlocks, blocks);
            Interlocked.Add(ref _profileFrames, inputFrames);
        }
        _position += inputFrames;
        // Only the bounded delayed tail remains once all source samples
        // have been consumed. No additional source reads or underruns.
        while (written < frames) Emit(0, 0);
        _delivered += frames;
        _busMixer?.PublishPeaks();
        return count;
    }
}
