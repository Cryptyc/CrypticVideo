using System.Globalization;
using System.Text.Json.Serialization;

namespace CrypticVideo.Models;

/// <summary>
/// An exact rational frame rate. NTSC rates such as 29.97 are stored as
/// 30000/1001 so FFmpeg and timecode arithmetic never drift from a rounded
/// decimal approximation.
/// </summary>
public sealed record SequenceFrameRate(int Numerator, int Denominator)
{
    public static readonly SequenceFrameRate Fps23_976 = new(24000, 1001);
    public static readonly SequenceFrameRate Fps24 = new(24, 1);
    public static readonly SequenceFrameRate Fps25 = new(25, 1);
    public static readonly SequenceFrameRate Fps29_97 = new(30000, 1001);
    public static readonly SequenceFrameRate Fps30 = new(30, 1);
    public static readonly SequenceFrameRate Fps50 = new(50, 1);
    public static readonly SequenceFrameRate Fps59_94 = new(60000, 1001);
    public static readonly SequenceFrameRate Fps60 = new(60, 1);

    public static IReadOnlyList<SequenceFrameRate> Standard { get; } = new[]
    {
        Fps23_976, Fps24, Fps25, Fps29_97, Fps30, Fps50, Fps59_94, Fps60
    };

    [JsonIgnore]
    public double Value => Numerator / (double)Denominator;

    /// <summary>Frames counted per timecode second (24, 25, 30, 50 or 60).</summary>
    [JsonIgnore]
    public int TimecodeBase => (int)Math.Round(Value);

    /// <summary>Drop-frame timecode exists only for 29.97 and 59.94.</summary>
    [JsonIgnore]
    public bool SupportsDropFrame =>
        Denominator == 1001 && Numerator is 30000 or 60000;

    /// <summary>FFmpeg rate syntax, for example "25" or "30000/1001".</summary>
    [JsonIgnore]
    public string Ffmpeg => Denominator == 1
        ? Numerator.ToString(CultureInfo.InvariantCulture)
        : $"{Numerator.ToString(CultureInfo.InvariantCulture)}/" +
          Denominator.ToString(CultureInfo.InvariantCulture);

    [JsonIgnore]
    public string Label => Denominator == 1
        ? $"{Numerator} fps"
        : (Value).ToString("0.###", CultureInfo.InvariantCulture) + " fps";

    [JsonIgnore]
    public bool IsValid => Standard.Contains(this);

    /// <summary>The standard rate closest to a probed media rate, or null if none is within 0.5%.</summary>
    public static SequenceFrameRate? Nearest(double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0) return null;
        var best = Standard.MinBy(rate => Math.Abs(rate.Value - fps))!;
        return Math.Abs(best.Value - fps) / best.Value <= 0.005 ? best : null;
    }

    public override string ToString() => Label;
}

public sealed record SequenceResolutionPreset(string Label, int Width, int Height)
{
    public override string ToString() => Label;
}

/// <summary>
/// Canvas and timebase of one sequence. Immutable so it can be captured by
/// undo snapshots and render snapshots without copying.
/// </summary>
public sealed record SequenceSettings
{
    public const int MinDimension = 128;
    public const int MaxDimension = 8192;

    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public SequenceFrameRate FrameRate { get; init; } = SequenceFrameRate.Fps30;
    /// <summary>Display drop-frame timecode (only honoured for 29.97/59.94).</summary>
    public bool DropFrame { get; init; }

    /// <summary>The historic fixed canvas used by every project before v21.</summary>
    public static SequenceSettings Default { get; } = new();

    public static IReadOnlyList<SequenceResolutionPreset> ResolutionPresets { get; } = new[]
    {
        new SequenceResolutionPreset("HD 720p · 1280 × 720 (16:9)", 1280, 720),
        new SequenceResolutionPreset("Full HD 1080p · 1920 × 1080 (16:9)", 1920, 1080),
        new SequenceResolutionPreset("4K UHD · 3840 × 2160 (16:9)", 3840, 2160),
        new SequenceResolutionPreset("DCI 4K · 4096 × 2160 (1.9:1)", 4096, 2160),
        new SequenceResolutionPreset("Vertical · 1080 × 1920 (9:16)", 1080, 1920),
        new SequenceResolutionPreset("Portrait · 1080 × 1350 (4:5)", 1080, 1350),
        new SequenceResolutionPreset("Square · 1080 × 1080 (1:1)", 1080, 1080),
        new SequenceResolutionPreset("SD 4:3 · 1440 × 1080", 1440, 1080)
    };

    [JsonIgnore]
    public bool UsesDropFrame => DropFrame && FrameRate.SupportsDropFrame;
    [JsonIgnore]
    public double AspectRatio => Width / (double)Height;

    [JsonIgnore]
    public string Summary =>
        $"{Width} × {Height} · {FrameRate.Label}" + (UsesDropFrame ? " DF" : "");

    public static bool IsValid(SequenceSettings? settings) =>
        settings is not null && settings.FrameRate is not null &&
        settings.FrameRate.IsValid &&
        settings.Width is >= MinDimension and <= MaxDimension &&
        settings.Height is >= MinDimension and <= MaxDimension &&
        settings.Width % 2 == 0 && settings.Height % 2 == 0;

    /// <summary>
    /// The largest even-sized rectangle with this canvas' aspect ratio that
    /// fits inside a bounding box. Used for the preview canvas and for
    /// exporting to an output of a different aspect ratio (letterbox).
    /// </summary>
    public (int Width, int Height) FitWithin(int boxWidth, int boxHeight)
    {
        var scale = Math.Min(boxWidth / (double)Width, boxHeight / (double)Height);
        var w = Math.Max(2, (int)Math.Round(Width * scale / 2) * 2);
        var h = Math.Max(2, (int)Math.Round(Height * scale / 2) * 2);
        return (Math.Min(w, boxWidth - boxWidth % 2), Math.Min(h, boxHeight - boxHeight % 2));
    }
}

/// <summary>SMPTE timecode formatting and parsing for a sequence timebase.</summary>
public static class SequenceTimecode
{
    public static long FrameAt(double seconds, SequenceFrameRate rate) =>
        (long)Math.Round(Math.Max(0, seconds) * rate.Value, MidpointRounding.AwayFromZero);

    public static double SecondsAt(long frame, SequenceFrameRate rate) =>
        Math.Max(0, frame) * (double)rate.Denominator / rate.Numerator;

    /// <summary>Exclusive frame bound for a nonnegative duration, including a
    /// partial final frame. The tiny tolerance removes round-trip floating
    /// error on frame-aligned rational timestamps.</summary>
    public static long LastExclusive(double duration, SequenceFrameRate rate)
    {
        if (!double.IsFinite(duration) || duration <= 0) return 0;
        var frames = duration * rate.Value;
        if (!double.IsFinite(frames) || frames >= long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(duration));
        // Account for rational timestamp round-trip error at long durations.
        var tolerance = Math.Max(1e-8, 2 * (Math.BitIncrement(frames) - frames));
        return Math.Max(1L, checked((long)Math.Ceiling(frames - tolerance)));
    }

    /// <summary>Bounded decoders and tiles use the same exclusive end as
    /// transport/export; reject counts that cannot fit their integer APIs.</summary>
    internal static int VideoFrameCount(double duration, SequenceFrameRate rate) =>
        checked((int)LastExclusive(duration, rate));

    internal static double VideoDuration(double duration, SequenceFrameRate rate, int prerollFrames = 0) =>
        SecondsAt(checked(LastExclusive(duration, rate) + prerollFrames), rate);

    public static double SnapSeconds(double seconds, SequenceFrameRate rate) =>
        SecondsAt(FrameAt(seconds, rate), rate);

    public static string Format(double seconds, SequenceSettings settings) =>
        FormatFrame(FrameAt(seconds, settings.FrameRate), settings);

    public static string FormatFrame(long frame, SequenceSettings settings)
    {
        var rate = settings.FrameRate;
        var nominal = rate.TimecodeBase;
        frame = Math.Max(0, frame);
        if (settings.UsesDropFrame)
        {
            // SMPTE 12M: skip frame numbers 0 and 1 (or 0–3 at 59.94) at the
            // start of every minute except each tenth minute.
            var drop = nominal / 15;
            var framesPer10Minutes = nominal * 600 - drop * 9;
            var framesPerMinute = nominal * 60 - drop;
            var tens = frame / framesPer10Minutes;
            var remainder = frame % framesPer10Minutes;
            frame += drop * 9 * tens;
            if (remainder > drop)
                frame += drop * ((remainder - drop) / framesPerMinute);
        }
        var ff = frame % nominal;
        var totalSeconds = frame / nominal;
        var separator = settings.UsesDropFrame ? ';' : ':';
        return string.Create(CultureInfo.InvariantCulture,
            $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}{separator}{ff:00}");
    }

    /// <summary>
    /// Parses HH:MM:SS:FF (or ';' before frames for drop-frame) into a
    /// frame number. Returns false for malformed or out-of-range fields.
    /// </summary>
    public static bool TryParseFrame(string text, SequenceSettings settings, out long frame)
    {
        frame = 0;
        var parts = text.Trim().Split(':', ';', '.');
        if (parts.Length != 4) return false;
        var fields = new int[4];
        for (var i = 0; i < 4; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out fields[i]))
                return false;
        var nominal = settings.FrameRate.TimecodeBase;
        if (fields[1] >= 60 || fields[2] >= 60 || fields[3] >= nominal) return false;
        var totalMinutes = fields[0] * 60L + fields[1];
        frame = (totalMinutes * 60 + fields[2]) * nominal + fields[3];
        if (settings.UsesDropFrame)
        {
            var drop = nominal / 15;
            if (fields[2] == 0 && fields[1] % 10 != 0 && fields[3] < drop) return false;
            frame -= drop * (totalMinutes - totalMinutes / 10);
        }
        return true;
    }
}
