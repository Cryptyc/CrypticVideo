using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>FFmpeg 9-compatible, non-destructive advanced colour filters.</summary>
internal static class AdvancedColourFilterBuilder
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>
        MissingLuts = new(StringComparer.OrdinalIgnoreCase);
    private static string N(double v) => ClipEffectFilterBuilder.Number(v);

    public static string Build(ColorGrade? grade, int bitDepth = 8)
    {
        if (grade is null || grade.IsNeutral) return "";
        if (!ColorGrade.IsValid(grade))
            throw new ArgumentOutOfRangeException(nameof(grade));

        var filters = "";
        // Define the advanced SDR boundary explicitly. Both the software
        // reference and the experimental native stages retain 16-bit RGB.
        if (bitDepth == 8 && (!(grade.Wheels?.IsNeutral ?? true) ||
            !(grade.Curves?.IsNeutral ?? true) || !string.IsNullOrEmpty(grade.CubeLutPath)))
            filters += ",format=gbrap16le";
        if (grade.Wheels is { IsNeutral: false } wheels)
        {
            static (double r, double g, double b) Balance(ColorWheelValue? wheel)
            {
                wheel ??= new ColorWheelValue();
                var red = wheel.Level * .18 + wheel.X * .33;
                var green = wheel.Level * .18 +
                    (-wheel.X * .5 + wheel.Y * .8660254) * .33;
                var blue = wheel.Level * .18 +
                    (-wheel.X * .5 - wheel.Y * .8660254) * .33;
                return (red, green, blue);
            }
            var lift = Balance(wheels.Lift);
            var gamma = Balance(wheels.Gamma);
            var gain = Balance(wheels.Gain);
            filters += ",colorbalance=rs=" + N(lift.r) +
                ":gs=" + N(lift.g) + ":bs=" + N(lift.b) +
                ":rm=" + N(gamma.r) + ":gm=" + N(gamma.g) +
                ":bm=" + N(gamma.b) +
                ":rh=" + N(gain.r) + ":gh=" + N(gain.g) +
                ":bh=" + N(gain.b) + ":pl=0";
        }

        if (grade.Curves is { IsNeutral: false } curves)
        {
            static string Points(double low, double mid, double high) =>
                "'0/0 0.25/" + N(.25 + low) +
                " 0.5/" + N(.5 + mid) +
                " 0.75/" + N(.75 + high) + " 1/1'";
            // FFmpeg's RGB spline curves are applied in the native filter;
            // each channel has fixed x positions, editable y offsets.
            filters += ",curves=master=" +
                Points(curves.MasterLow, curves.MasterMid, curves.MasterHigh) +
                ":red=" + Points(curves.RedLow, curves.RedMid, curves.RedHigh) +
                ":green=" + Points(curves.GreenLow, curves.GreenMid, curves.GreenHigh) +
                ":blue=" + Points(curves.BlueLow, curves.BlueMid, curves.BlueHigh);
        }

        // Secondary qualification sees the corrected image, before the creative LUT.
        var secondaries = SecondaryColourSlots.Active(grade).ToArray();
        if (secondaries.Length != 0)
        {
            // The production HDR clip boundary is already limited-range
            // Rec.2020 YUV. An upstream RGB filter may require an explicit
            // matrix when returning to this representation.
            if (bitDepth == 10)
                filters += ",scale=out_color_matrix=bt2020:out_range=tv,format=yuva444p10le";
            filters += SecondaryColourFilterBuilder.BuildStack(secondaries, bitDepth);
        }

        if (!string.IsNullOrEmpty(grade.CubeLutPath))
        {
            if (File.Exists(grade.CubeLutPath))
                filters += CubeLutService.Filter(grade.CubeLutPath);
            else if (MissingLuts.TryAdd(grade.CubeLutPath, 0))
                DiagnosticsLog.Write(
                    "Offline colour LUT skipped without altering saved grade: " +
                    grade.CubeLutPath);
            // A missing optional LUT never stops the entire sequence from
            // previewing. The original path stays in the project model so
            // relinking/restoring the LUT restores the intended look.
        }

        return filters;
    }
}
