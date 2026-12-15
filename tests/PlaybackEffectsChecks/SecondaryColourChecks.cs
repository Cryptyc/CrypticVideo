using System.Diagnostics;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class SecondaryColourChecks
{
    private static void Expect(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static void Contracts()
    {
        var neutral = new ColorGrade();
        var secondary = new SecondaryColourCorrection(Hue: 350, HueShift: 120);
        var grade = neutral with { Secondary = secondary };
        Expect(!grade.IsNeutral && ColorGrade.IsValid(grade), "Active secondary was not recognised");
        Expect(ClipEffectFilterBuilder.ColourGrade(neutral) == "", "Neutral grade must remain pass-through");
        Expect(ClipEffectFilterBuilder.ColourGrade(grade).Contains(SecondaryColourFilterBuilder.CompiledEnabled
            ? "format=gbrap16le,cvqualifier=" : "format=gbrap16le,geq="),
            "Shared grade builder omitted secondary");
        Expect(ClipEffectFilterBuilder.ColourGrade(grade with { Enabled = false }) == "",
            "Disabled grade rendered");
        Expect(ClipEffectFilterBuilder.ColourGrade(grade with { Secondary = secondary with { Enabled = false } }) == "",
            "Disabled secondary rendered");
        Expect(!ColorGrade.IsValid(grade with { Secondary = secondary with { Hue = double.NaN } }),
            "Non-finite hue accepted");
        Expect(!ColorGrade.IsValid(grade with { Secondary = secondary with { SaturationMin = .8, SaturationMax = .1 } }),
            "Inverted saturation range accepted");
        Expect(!ColorGrade.IsValid(grade with { Secondary = secondary with { LightnessMin = .8, LightnessMax = .1 } }),
            "Inverted lightness range accepted");
        var multi = SecondaryColourSlots.With(grade, 2, new SecondaryColourCorrection(Hue: 120, HueShift: 120));
        Expect(SecondaryColourSlots.Active(multi).Count() == 2, "Active secondary order/slot count");
        Expect(SecondaryColourSlots.Get(multi, 2)?.Hue == 120 && SecondaryColourSlots.Get(multi, 1) is null,
            "Independent slot assignment");
        Expect(JsonSerializer.Deserialize<ColorGrade>(JsonSerializer.Serialize(multi)) == multi, "Multiple secondary round-trip");
        Expect(SecondaryColourFilterBuilder.BuildStack(SecondaryColourSlots.Active(multi).ToArray(), 8, false)
            .Split("format=gbrap16le,geq=").Length == 3, "Multiple reference secondary filters missing");
        Expect(SecondaryColourFilterBuilder.BuildStack(SecondaryColourSlots.Active(multi).ToArray(), 8, true)
            .Split("cvqualifier=").Length == 2, "Compiled secondary stack must fuse into one filter");
        var native = GpuCompositePlan.NativeSecondaryDescriptor(secondary);
        Expect(native.Value.X == 32 && native.Value.Y == 0 && native.Value.Z == 350 &&
            native.Second.Z == 120 && native.Flags.X == 0, "Native secondary opcode packing");
        var red = SecondaryQualifierMath.Hsl(1, 0, 0);
        Expect(SecondaryQualifierMath.Weight(secondary, red.Hue, red.Saturation, red.Lightness) == 1,
            "Circular CPU matte qualification");
        Expect(SecondaryColourSlots.Preset(1, secondary).HueShift == secondary.HueShift,
            "Preset must preserve existing correction");
        // The diagnostic must qualify red and green separately, rather than
        // averaging them into an unselected yellow input.
        byte[] rasterBytes = [255,255,0,0,0,0,255,255, 0,0,255,255,0,0,255,255];
        var raster = new SecondaryQualifierRaster(2,1,rasterBytes);
        var matte = raster.Preview(1,1,new SecondaryColourCorrection(Hue:0,HueWidth:10,HueFeather:0),false,CancellationToken.None);
        Expect(matte[0] == 128 && matte[1] == 128 && matte[2] == 128 && matte[3] == 255,
            "Qualifier matte must be evaluated before downsampling");
        Expect(raster.Sample(.1,.5).Hue == 0 && raster.Sample(.9,.5).Hue == 120,
            "Eyedropper must use full-resolution sample coordinates");
        var saved = JsonSerializer.Serialize(grade);
        Expect(JsonSerializer.Deserialize<ColorGrade>(saved) == grade, "Secondary JSON round-trip failed");
        Expect(JsonSerializer.Deserialize<ColorGrade>("{}") is { Secondary: null, IsNeutral: true },
            "Legacy/default grade should remain neutral");
    }

    public static async Task PixelsAsync(string ffmpeg)
    {
        // Red, blue, white and green with independent alpha, repeated on four rows.
        byte[] row = [255,0,0,123, 0,0,255,45, 255,255,255,77, 0,255,0,255];
        var input = Enumerable.Range(0, 4).SelectMany(_ => row).ToArray();
        async Task<byte[]> RenderGrade(ColorGrade grade, byte[] pixels, string format = "rgba", int bitDepth = 8, string prefix = "", string? workingFormat = null, string? tail = null, string? filterOverride = null)
        {
            var start = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            var filter = prefix + "format=" + (workingFormat ?? format) +
                (filterOverride ?? ClipEffectFilterBuilder.ColourGrade(grade, bitDepth)) + (tail ?? ",format=" + format);
            foreach (var arg in new[] { "-v", "error", "-filter_threads", "1", "-f", "rawvideo",
                "-pixel_format", format, "-video_size", "4x4", "-i", "pipe:0",
                "-vf", filter, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", format, "pipe:1" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg failed to start");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var output = new MemoryStream();
            var read = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(pixels, timeout.Token);
                process.StandardInput.Close();
                await Task.WhenAll(read, process.WaitForExitAsync(timeout.Token));
                var diagnostic = await error;
                Expect(process.ExitCode == 0, "Secondary FFmpeg failure: " + diagnostic);
                Expect(output.Length == pixels.Length, "Unexpected secondary frame size");
                return output.ToArray();
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }

        Task<byte[]> Render(SecondaryColourCorrection secondary) =>
            RenderGrade(new ColorGrade(Secondary: secondary), input);

        // Explicit channel curves must not suppress the master curve.
        byte[] grey = Enumerable.Range(0,16).SelectMany(_=>new byte[]{128,128,128,123}).ToArray();
        var master = await RenderGrade(new ColorGrade(Curves:new RgbCurves(MasterMid:.1)),grey);
        Expect(master[0]>145 && master[1]>145 && master[2]>145 && master[3]==123,
            "Master curve was ignored or changed alpha.");
        var rotated = await Render(new(Hue: 350, HueWidth: 20, HueFeather: 0, HueShift: 120));
        Expect(rotated[0] <= 2 && rotated[1] >= 253 && rotated[2] <= 2,
            "Circular red selection did not rotate to green");
        Expect(rotated.Skip(4).Take(12).SequenceEqual(row.Skip(4)),
            "Non-selected colours changed");
        Expect(Enumerable.Range(0, 16).All(i => rotated[i * 4 + 3] == input[i * 4 + 3]),
            "Secondary changed alpha");

        var excluded = await Render(new(Hue: 0, HueWidth: 20, HueFeather: 0,
            LightnessMin: .7, RangeFeather: 0, HueShift: 120));
        Expect(excluded.SequenceEqual(input), "Lightness gate failed");
        var feathered = await Render(new(Hue: 30, HueWidth: 20, HueFeather: 20, HueShift: 120));
        Expect(feathered[0] is > 110 and < 145 && feathered[1] is > 110 and < 145,
            "Hue feather did not blend original and corrected pixels");
        var desaturated = await Render(new(Hue: 0, HueWidth: 20, HueFeather: 0, SaturationScale: 0));
        Expect(desaturated[0] is > 125 and < 130 && Math.Abs(desaturated[1] - desaturated[0]) <= 1 &&
            Math.Abs(desaturated[2] - desaturated[0]) <= 1, "Selective saturation failed");

        var ordered = SecondaryColourSlots.With(new ColorGrade(Secondary: new(Hue: 0, HueWidth: 20, HueFeather: 0, HueShift: 120)),
            1, new(Hue: 120, HueWidth: 20, HueFeather: 0, HueShift: 120));
        var two = await RenderGrade(ordered, input);
        Expect(two[0] <= 2 && two[1] <= 2 && two[2] >= 253 && two[3] == row[3], "Ordered qualifiers must see prior output");
        Expect(two.Where((_,i) => i % 4 == 3).SequenceEqual(input.Where((_,i) => i % 4 == 3)), "Multiple qualifiers changed alpha");

        if (SecondaryColourFilterBuilder.CompiledEnabled)
        {
            var rng = new Random(146);
            var slots = new[] { new SecondaryColourCorrection(Hue:350,HueWidth:25,HueFeather:0,HueShift:120),
                new SecondaryColourCorrection(Hue:120,HueShift:-40,SaturationScale:.7),
                new SecondaryColourCorrection(Hue:240,LightnessShift:.05),
                new SecondaryColourCorrection(HueWidth:180,SaturationScale:.9) };
            foreach (var depth in new[] { 8, 10 })
            {
                string fmt = depth == 10 ? "yuva444p10le" : "gbrap16le";
                string tags = depth == 10 ? "setparams=range=limited:color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc," : "";
                for (int i=0;i<8;i++)
                {
                    var pixels = Enumerable.Range(0,64).SelectMany(_ => BitConverter.GetBytes((ushort)rng.Next(depth==10?1024:65536))).ToArray();
                    var reference = await RenderGrade(new ColorGrade(),pixels,fmt,depth,tags,
                        filterOverride:SecondaryColourFilterBuilder.BuildStack(slots,depth,false));
                    var accelerated = await RenderGrade(new ColorGrade(),pixels,fmt,depth,tags,
                        filterOverride:SecondaryColourFilterBuilder.BuildStack(slots,depth,true));
                    for(int n=0;n<64;n++)
                        Expect(Math.Abs(BitConverter.ToUInt16(reference,n*2)-BitConverter.ToUInt16(accelerated,n*2)) <= (n>=48?0:1),
                            "Compiled/reference secondary pixel mismatch at " + n);
                }
            }
        }

        // HDR-code values with neutral chroma and independent 10-bit alpha.
        // An active but non-matching qualifier must retain the precision and
        // preserve alpha through explicit Rec.2020 YUV/RGB conversion.
        static byte[] Planes(params ushort[][] values) =>
            values.SelectMany(v => Enumerable.Range(0, 16).SelectMany(i => BitConverter.GetBytes(v[i % v.Length]))).ToArray();
        var hdr = Planes([64,300,500,900], [512], [512], [0,123,777,1023]);
        var extended = Planes([128,0,1023,940], [960,0,1023,512], [960,1023,0,512], [0,123,777,1023]);
        var hdrGrade = new ColorGrade(Secondary: new(Hue: 300, HueWidth: 10, HueFeather: 0, HueShift: 120));
        // Non-neutral HDR colour fixture uses encoded RGB values, then the
        // declared Rec.2020 matrix to author a 10-bit YUV input.
        var hdrRgb = Planes([4000,45000,35000,5000], [5000,6000,35000,44000],
            [45000,6000,35000,5000], [0,12300,50000,65535]);
        // Convert and decode via an independent FFmpeg graph in the same
        // executable, retaining 16-bit RGB for numeric comparisons.
        foreach (var transfer in new[] { "smpte2084", "arib-std-b67" })
        {
            var prefix = "setparams=range=limited:color_primaries=bt2020:color_trc=" + transfer + ":colorspace=bt2020nc,";
            var rendered = await RenderGrade(hdrGrade, hdr, "yuva444p10le", 10, prefix);
            var untouched = await RenderGrade(hdrGrade, extended, "yuva444p10le", 10, prefix);
            Expect(untouched.SequenceEqual(extended), transfer + " out-of-gamut/extended-range samples changed");
            for (int i = 0; i < hdr.Length; i += 2)
            {
                var expected = BitConverter.ToUInt16(hdr, i);
                var actual = BitConverter.ToUInt16(rendered, i);
                Expect(Math.Abs(actual - expected) <= (i >= 96 ? 0 : 1), transfer + " precision/alpha regression");
            }
            // Test a saturated fixture in working YUV, using explicit
            // authored RGB -> YUV conversion before the grade.
            var rgbPrefix = "setparams=range=full:color_primaries=bt2020:color_trc=" + transfer +
                ":colorspace=gbr,zscale=min=gbr:m=2020_ncl:rin=full:r=limited,";
            var tail = ",zscale=min=2020_ncl:m=gbr:rin=limited:r=full,format=gbrap16le";
            var comparison = new ColorGrade(Secondary: new(Hue: 0, HueWidth: 30, HueFeather: 0, HueShift: 120));
            var baselineRgb = await RenderGrade(new ColorGrade(), hdrRgb, "gbrap16le", 10, rgbPrefix, "yuva444p10le", tail);
            var changedRgb = await RenderGrade(comparison, hdrRgb, "gbrap16le", 10, rgbPrefix, "yuva444p10le", tail);
            Expect(BitConverter.ToUInt16(changedRgb, 0) > 40000 &&
                BitConverter.ToUInt16(changedRgb, 64) < 10000, transfer + " selected red did not become green");
            for (int i = 0; i < 64; i++)
            {
                if (i < 48 && i % 4 == 0) continue;
                Expect(Math.Abs(BitConverter.ToUInt16(baselineRgb, 2*i) -
                    BitConverter.ToUInt16(changedRgb, 2*i)) <= (i >= 48 ? 0 : 200),
                    transfer + " unselected color/alpha drift");
            }
        }
    }
}
