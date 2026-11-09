namespace CrypticVideo.Models;

/// <summary>
/// Fixed input points (25%, 50%, 75%), with output corrections
/// expressed as offsets. Values stay strictly increasing at [-.12,.12].
/// Immutable positional properties keep undo, copy and JSON snapshots safe.
/// </summary>
public sealed record RgbCurves(
    double MasterLow = 0, double MasterMid = 0, double MasterHigh = 0,
    double RedLow = 0, double RedMid = 0, double RedHigh = 0,
    double GreenLow = 0, double GreenMid = 0, double GreenHigh = 0,
    double BlueLow = 0, double BlueMid = 0, double BlueHigh = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral =>
        new[] { MasterLow, MasterMid, MasterHigh, RedLow, RedMid, RedHigh,
            GreenLow, GreenMid, GreenHigh, BlueLow, BlueMid, BlueHigh }
            .All(v => Math.Abs(v) < 1e-6);

    public static bool IsValid(RgbCurves? curves) =>
        curves is not null &&
        new[] { curves.MasterLow, curves.MasterMid, curves.MasterHigh,
            curves.RedLow, curves.RedMid, curves.RedHigh,
            curves.GreenLow, curves.GreenMid, curves.GreenHigh,
            curves.BlueLow, curves.BlueMid, curves.BlueHigh }
        .All(v => double.IsFinite(v) && v is >= -.12 and <= .12);

    public double Get(int channel, int point) => (channel, point) switch
    {
        (0, 0) => MasterLow, (0, 1) => MasterMid, (0, 2) => MasterHigh,
        (1, 0) => RedLow, (1, 1) => RedMid, (1, 2) => RedHigh,
        (2, 0) => GreenLow, (2, 1) => GreenMid, (2, 2) => GreenHigh,
        (3, 0) => BlueLow, (3, 1) => BlueMid, (3, 2) => BlueHigh,
        _ => 0
    };

    public RgbCurves With(int channel, int point, double value)
    {
        value = Math.Clamp(value, -.12, .12);
        return (channel, point) switch
        {
            (0, 0) => this with { MasterLow = value },
            (0, 1) => this with { MasterMid = value },
            (0, 2) => this with { MasterHigh = value },
            (1, 0) => this with { RedLow = value },
            (1, 1) => this with { RedMid = value },
            (1, 2) => this with { RedHigh = value },
            (2, 0) => this with { GreenLow = value },
            (2, 1) => this with { GreenMid = value },
            (2, 2) => this with { GreenHigh = value },
            (3, 0) => this with { BlueLow = value },
            (3, 1) => this with { BlueMid = value },
            (3, 2) => this with { BlueHigh = value },
            _ => this
        };
    }
}

/// <summary>Chroma puck axes (-1..1) plus luminance offset (-1..1).</summary>
public sealed record ColorWheelValue(double X = 0, double Y = 0, double Level = 0)
{
    public static bool IsValid(ColorWheelValue? value) => value is not null &&
        double.IsFinite(value.X) && double.IsFinite(value.Y) &&
        double.IsFinite(value.Level) &&
        value.X is >= -1 and <= 1 && value.Y is >= -1 and <= 1 &&
        value.Level is >= -1 and <= 1 &&
        value.X * value.X + value.Y * value.Y <= 1.00001;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral => Math.Abs(X) < 1e-6 &&
        Math.Abs(Y) < 1e-6 && Math.Abs(Level) < 1e-6;
}

public sealed record ThreeWayWheels(
    ColorWheelValue? Lift = null,
    ColorWheelValue? Gamma = null,
    ColorWheelValue? Gain = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral => (Lift?.IsNeutral ?? true) &&
        (Gamma?.IsNeutral ?? true) && (Gain?.IsNeutral ?? true);

    public static bool IsValid(ThreeWayWheels? wheels) =>
        wheels is not null &&
        (wheels.Lift is null || ColorWheelValue.IsValid(wheels.Lift)) &&
        (wheels.Gamma is null || ColorWheelValue.IsValid(wheels.Gamma)) &&
        (wheels.Gain is null || ColorWheelValue.IsValid(wheels.Gain));

    public ColorWheelValue Get(int index) => index switch
    {
        0 => Lift ?? new(), 1 => Gamma ?? new(), _ => Gain ?? new()
    };
    public ThreeWayWheels With(int index, ColorWheelValue value) =>
        index switch
        {
            0 => this with { Lift = value },
            1 => this with { Gamma = value },
            _ => this with { Gain = value }
        };
}
