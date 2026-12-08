using System.Buffers.Binary;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Persistent per-track FFmpeg stems with a managed, sample-clocked
/// output mixer. The compatibility graph remains authoritative for master
/// mastering, sidechain processing, nested graphs and plug-in hosting.</summary>
internal sealed class RealtimeAudioMix
{
    public const int Rate = 48000;
    private const int MaxStems = 4;
    internal sealed record MixParameters(AudioTrackSettings[] Strips, double MasterGain,
        bool AnySolo);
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
        if (master.LimiterEnabled || master.LoudnessNormalizeEnabled ||
            strips is null || strips.Any(s => s.DuckingEnabled) ||
            Vst3AudioPreparation.HasEffects(sequence) ||
            sequence.Clips.Any(c => c.NestedSequence is not null))
            return null;

        // Keep every audio-bearing bus decoded, including muted/non-solo
        // buses: unmuting is an atomic control change, never a decoder seek.
        var neutral = sequence with
        {
            AudioTracks = strips.Select(s => s with
            {
                Mute = false, Solo = false, GainDb = 0, Pan = 0,
                GainAutomation = null, PanAutomation = null
            }).ToArray(),
            MasterAudio = master with { GainDb = 0 }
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
        var parameters = new MixParameters(tracks.Select(t => strips[t] with
        {
            GainAutomation = strips[t].GainAutomation?.ToArray(),
            PanAutomation = strips[t].PanAutomation?.ToArray()
        }).ToArray(), Math.Pow(10, master.GainDb / 20), strips.Any(s => s.Solo));
        return new RealtimeAudioMix(stems, tracks, parameters,
            PlaybackAudioIdentity.Of(neutral), sequence.AudioAutomationStart);
    }

    public bool CompatibleWith(RealtimeAudioMix other) =>
        _automationStart == other._automationStart &&
        _tracks.SequenceEqual(other._tracks) &&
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
    private readonly double[] _sum = new double[BlockFrames * 2];
    private readonly double[] _lastLeft, _lastRight, _fromLeft, _fromRight;
    private RealtimeAudioMix.MixParameters? _previous;
    private int _ramp;
    private long _position, _underruns;

    public WaveFormat WaveFormat { get; } = new(RealtimeAudioMix.Rate, 16, 2);
    public long UnderrunFrames => Interlocked.Read(ref _underruns);

    public RealtimeAudioOutputProvider(BufferedWaveProvider[] buffers,
        RealtimeAudioMix? mix, double origin, double end)
    {
        _buffers = buffers;
        _mix = mix;
        _origin = origin + (mix?.AutomationStart ?? 0);
        _length = Math.Max(0, (long)Math.Round(end * RealtimeAudioMix.Rate) -
            (long)Math.Round(origin * RealtimeAudioMix.Rate));
        _lastLeft = new double[buffers.Length];
        _lastRight = new double[buffers.Length];
        _fromLeft = new double[buffers.Length];
        _fromRight = new double[buffers.Length];
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        // Output APIs request complete stereo frames. Zero any trailing bytes
        // and the device's final partial buffer, without counting an underrun.
        Array.Clear(buffer, offset, count);
        var frames = (int)Math.Min(count / 4L, Math.Max(0, _length - _position));
        if (frames == 0) return count;
        if (_mix is null)
        {
            var bytes = _buffers[0].Read(buffer, offset, frames * 4);
            if (bytes < frames * 4) Interlocked.Add(ref _underruns, frames - bytes / 4);
            _position += frames;
            return count;
        }

        var parameters = _mix.Parameters;
        if (_previous is not null && !ReferenceEquals(_previous, parameters))
        {
            Array.Copy(_lastLeft, _fromLeft, _lastLeft.Length);
            Array.Copy(_lastRight, _fromRight, _lastRight.Length);
            _ramp = RampFrames;
        }
        _previous = parameters;
        for (var done = 0; done < frames;)
        {
            var n = Math.Min(BlockFrames, frames - done);
            Array.Clear(_sum, 0, n * 2);
            for (var track = 0; track < _buffers.Length; track++)
            {
                var read = _buffers[track].Read(_scratch, 0, n * 8);
                if (read < n * 8) Interlocked.Add(ref _underruns, n - read / 8);
                var strip = parameters.Strips[track];
                var active = !strip.Mute && (!parameters.AnySolo || strip.Solo);
                var staticGain = active ? parameters.MasterGain * Math.Pow(10, strip.GainDb / 20) : 0;
                var staticPan = Math.Clamp(strip.Pan, -1, 1);
                for (var i = 0; i < n; i++)
                {
                    var time = _origin + (_position + done + i) / (double)RealtimeAudioMix.Rate;
                    var gain = active && strip.GainAutomation is { Count: > 0 }
                        ? parameters.MasterGain * Math.Pow(10, RealtimeAudioMix.ValueAt(
                            strip.GainAutomation, time, strip.GainDb) / 20)
                        : staticGain;
                    var pan = strip.PanAutomation is { Count: > 0 }
                        ? Math.Clamp(RealtimeAudioMix.ValueAt(strip.PanAutomation, time, staticPan), -1, 1)
                        : staticPan;
                    var left = gain * Math.Cos(Math.Max(0, pan) * Math.PI / 2);
                    var right = gain * Math.Cos(Math.Max(0, -pan) * Math.PI / 2);
                    if (_ramp > i)
                    {
                        var t = (RampFrames - _ramp + i + 1) / (double)RampFrames;
                        left = _fromLeft[track] + (left - _fromLeft[track]) * t;
                        right = _fromRight[track] + (right - _fromRight[track]) * t;
                    }
                    _lastLeft[track] = left;
                    _lastRight[track] = right;
                    if (i * 8 + 8 > read) continue;
                    var l = BinaryPrimitives.ReadSingleLittleEndian(_scratch.AsSpan(i * 8, 4));
                    var r = BinaryPrimitives.ReadSingleLittleEndian(_scratch.AsSpan(i * 8 + 4, 4));
                    if (float.IsFinite(l)) _sum[i * 2] += l * left;
                    if (float.IsFinite(r)) _sum[i * 2 + 1] += r * right;
                }
            }
            for (var i = 0; i < n * 2; i++)
            {
                var value = double.IsFinite(_sum[i]) ? Math.Clamp(_sum[i], -1, 1) : 0;
                var sample = (short)Math.Clamp(Math.Round(value * 32768), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset + done * 4 + i * 2, 2), sample);
            }
            _ramp = Math.Max(0, _ramp - n);
            done += n;
        }
        _position += frames;
        return count;
    }
}
