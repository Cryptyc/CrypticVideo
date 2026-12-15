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
            filters += ",curves=all=" +
                Points(curves.MasterLow, curves.MasterMid, curves.MasterHigh) +
                ":red=" + Points(curves.RedLow, curves.RedMid, curves.RedHigh) +
                ":green=" + Points(curves.GreenLow, curves.GreenMid, curves.GreenHigh) +
                ":blue=" + Points(curves.BlueLow, curves.BlueMid, curves.BlueHigh);
        }

        // Secondary qualification sees the corrected image, before the creative LUT.
        var secondaries = SecondaryColourSlots.Active(grade).ToArray();
        if (secondaries.Length != 0)
        {
            // Qualify in encoded working RGB, not a default BT.601 conversion.
            // All slots share one explicit Rec.2020 YUV/RGB round-trip in HDR.
            // zscale preserves the existing transfer (PQ or HLG), primaries
            // and alpha; no tone mapping occurs here.
            if (bitDepth == 10)
                filters += ",scale=out_color_matrix=bt2020:out_range=tv,format=yuva444p10le" +
                    ",zscale=min=2020_ncl:m=gbr:rin=limited:r=full,format=gbrap16le";
            foreach (var secondary in secondaries)
                filters += SecondaryColourFilterBuilder.Build(secondary);
            if (bitDepth == 10)
                filters += ",zscale=min=gbr:m=2020_ncl:rin=full:r=limited,format=yuva444p10le";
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
