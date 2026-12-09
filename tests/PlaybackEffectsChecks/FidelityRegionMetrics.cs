using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Services;
using Microsoft.Win32;

namespace CrypticVideo.Tests;

/// <summary>Independent fixture oracles and spatial metrics; no renderer
/// dependencies beyond fixed frame dimensions and the error contract.</summary>
internal static class FidelityRegionMetrics
{
    private const int W = RenderingFidelityService.Width, H = RenderingFidelityService.Height;
    private const int Columns = 8, Rows = 6, Rate = 48000;
    internal sealed record Tile(int Column, int Row, double Mean, double SeverePercent, int Maximum, bool Passed);
    internal sealed record Result(bool Passed, IReadOnlyList<Tile> Tiles);

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static Result Compare(byte[] gold, byte[] actual, RenderingFidelityService.Limits limits)
    {
        Require(gold.Length == W * H * 4 && actual.Length == gold.Length, "Invalid region raster");
        var tiles = new List<Tile>();
        for (int row = 0; row < Rows; row++)
        for (int column = 0; column < Columns; column++)
        {
            int left = column * W / Columns, right = (column + 1) * W / Columns;
            int top = row * H / Rows, bottom = (row + 1) * H / Rows;
            int count = (right - left) * (bottom - top);
            long sum = 0; int severe = 0, maximum = 0;
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                int offset = (y * W + x) * 4, pixel = 0;
                for (int c = 0; c < 3; c++)
                {
                    int delta = Math.Abs(gold[offset+c] - actual[offset+c]);
                    sum += delta; pixel = Math.Max(pixel, delta);
                }
                maximum = Math.Max(maximum, pixel);
                if (pixel > 30) severe++;
            }
            double mean = sum / (3.0 * count), percent = 100.0 * severe / count;
            // Provisional local limits: prevent a single ruined region from
            // disappearing into a globally acceptable average.
            tiles.Add(new Tile(column, row, mean, percent, maximum,
                mean <= 2 * limits.MaxMeanAbsoluteError &&
                percent <= Math.Min(100, 3 * limits.MaxSeverePixelPercent + 2)));
        }
        return new Result(tiles.All(t => t.Passed), tiles);
    }

    internal static void WriteDiff(string path, byte[] gold, byte[] actual)
    {
        Require(gold.Length == W * H * 4 && actual.Length == gold.Length, "Invalid diff raster");
        // Portable binary PPM, 4x RGB error amplification, no image library.
        using var stream = File.Create(path);
        stream.Write(Encoding.ASCII.GetBytes($"P6\n{W} {H}\n255\n"));
        var row = new byte[W * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
                for (int c = 0; c < 3; c++)
                {
                    int offset = (y * W + x) * 4 + 2 - c;
                    row[x * 3 + c] = (byte)Math.Min(255, Math.Abs(gold[offset] - actual[offset]) * 4);
                }
            stream.Write(row);
        }
    }

    internal static void CheckRegionContract()
    {
        var gold = new byte[W * H * 4]; var actual = new byte[gold.Length];
        // One completely damaged tile is only 2.08% of the entire image.
        // A moderate error can pass the global limits yet must fail locally.
        for (int y = 0; y < H / Rows; y++)
        for (int x = 0; x < W / Columns; x++)
            for (int c = 0; c < 3; c++) actual[(y*W+x)*4+c] = 25;
        var limits = RenderingFidelityService.Limits.Software;
        Require(RenderingFidelityService.Compare(gold, actual, limits).Passed &&
            !Compare(gold, actual, limits).Passed && Compare(gold, gold, limits).Passed,
            "Local metric failed to detect damage hidden in the global average");
    }

    private static double MeanPatch(byte[] pixels, double x, double y)
    {
        int cx = (int)(W*x), cy = (int)(H*y); double sum = 0;
        for (int j = cy-4; j <= cy+4; j++)
        for (int i = cx-4; i <= cx+4; i++)
            for (int c = 0; c < 3; c++) sum += pixels[(j*W+i)*4+c];
        return sum / (81*3);
    }

    internal static void CheckKnownMask(long frame, byte[] pixels)
    {
        // Background RGB 32; white overlay on a moving ellipse. Probe
        // interior and exterior points far away from antialiased edges.
        var left = MeanPatch(pixels, .10, .5);
        var right = MeanPatch(pixels, .90, .5);
        Require(left < 65 && right < 65, "Known-mask outside region was overwritten");
        if (frame is 14 or 15 or 75)
            Require(MeanPatch(pixels,.5,.5) < 65, "Overlay visible outside wipe/clip boundary");
        if (frame is 30 or 45 or 60)
        {
            double center = .25 + .5 * (frame-15) / 60.0;
            Require(MeanPatch(pixels,center,.5) > 220, "Known tracked ellipse interior missing");
            double oldOrFuture = frame <= 45 ? .78 : .22;
            Require(MeanPatch(pixels,oldOrFuture,.5) < 65, "Mask tracking/visibility was ignored");
        }
    }

    internal static void CheckHdrRamp(byte[] frame)
    {
        Require(frame.Length == W * H * 3, "Invalid HDR fixture raster");
        int Sample(int offset, int width, int x, int y) =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(offset + (y*width+x)*2,2));
        foreach (double u in new[] { .10, .30, .50, .70, .90 })
        {
            int x = (int)(u*(W-1));
            double expected = 64 + 876.0*x/(W-1);
            Require(Math.Abs(Sample(0,W,x,H/4)-expected) <= 32, "HDR ramp code value lost");
        }
        Require(Math.Abs(Sample(0,W,W/8,3*H/4)-920) <= 32 &&
            Math.Abs(Sample(0,W,7*W/8,3*H/4)-480) <= 32, "HDR highlight detail lost");
        int luma = W*H*2, chroma = W*H/2;
        Require(Math.Abs(Sample(luma,W/2,W/8,3*H/8)-640) <= 32 &&
            Math.Abs(Sample(luma+chroma,W/2,W/8,3*H/8)-384) <= 32 &&
            Math.Abs(Sample(luma,W/2,3*W/8,3*H/8)-384) <= 32 &&
            Math.Abs(Sample(luma+chroma,W/2,3*W/8,3*H/8)-640) <= 32,
            "HDR chroma patch was clipped or swapped");
    }

    private static async Task<float[]> DecodeAudioAsync(string path, CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v","error","-nostdin","-i",path,"-map","0:a:0","-vn",
            "-t","3","-ar","48000","-ac","2","-c:a","pcm_f32le","-f","f32le","pipe:1" })
            info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info,"Fidelity PCM decode",
            token, GlobalResourceManager.Priority.Normal, executionLimit: TimeSpan.FromSeconds(45));
        var bytes = new byte[Rate*3*2*4];
        await child.Process.StandardOutput.BaseStream.ReadExactlyAsync(bytes, child.ExecutionToken);
        Require(await child.Process.StandardOutput.BaseStream.ReadAsync(new byte[1], child.ExecutionToken)==0,
            "Audio decode exceeded requested duration");
        await child.WaitForSuccessAsync("Fidelity PCM decode failed", child.ExecutionToken);
        var pcm = new float[bytes.Length/4];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i*4,4)));
            Require(float.IsFinite(pcm[i]), "Nonfinite audio sample");
        }
        return pcm;
    }

    private static double Rms(float[] pcm, int ch, double start, double end)
    {
        int a=(int)(start*Rate), b=(int)(end*Rate); double sum=0;
        for(int i=a;i<b;i++) { double x=pcm[i*2+ch]; sum+=x*x; }
        return Math.Sqrt(sum/(b-a));
    }

    private static (double Correlation,double Gain) Signal(float[] gold,float[] pcm,int ch,double start,double end)
    {
        int a=(int)(start*Rate), b=(int)(end*Rate);
        double xy=0,xx=0,yy=0;
        for(int i=a;i<b;i++)
        {
            double x=gold[i*2+ch], y=pcm[i*2+ch]; xx+=x*x;yy+=y*y;xy+=x*y;
        }
        return (xx>0 && yy>0 ? xy/Math.Sqrt(xx*yy) : 0, xx>0 ? Math.Sqrt(yy/xx) : 0);
    }

    private static (double Start,double End) Envelope(float[] pcm,int ch)
    {
        const int block=240; int first=-1,last=-1;
        for(int i=0;i<Rate*3;i+=block)
        {
            double sum=0;
            for(int j=i;j<i+block;j++) { double x=pcm[j*2+ch];sum+=x*x; }
            if(Math.Sqrt(sum/block)<.015) continue;
            if(first<0)first=i;last=i+block;
        }
        Require(first>=0 && last>first,"Audio envelope is silent");
        return (first/(double)Rate,last/(double)Rate);
    }

    internal static async Task<object> CheckAudioAsync(string source,string delivery,CancellationToken token)
    {
        var gold=await DecodeAudioAsync(source,token);
        var pcm=await DecodeAudioAsync(delivery,token);
        var results=new List<object>();
        for(int ch=0;ch<2;ch++)
        {
            double start=ch==0?.25:.75, end=ch==0?2.25:2.75;
            var sourceEnvelope=Envelope(gold,ch);
            var outputEnvelope=Envelope(pcm,ch);
            var signal=Signal(gold,pcm,ch,start+.12,end-.12);
            double quiet=ch==0?Rms(pcm,ch,2.4,2.6):Rms(pcm,ch,.4,.6);
            Require(Math.Abs(sourceEnvelope.Start-start)<=.025 && Math.Abs(sourceEnvelope.End-end)<=.025,
                "Source fixture audio markers are incorrect");
            Require(Math.Abs(outputEnvelope.Start-start)<=.025 && Math.Abs(outputEnvelope.End-end)<=.025,
                "Audio marker shifted relative to timeline clock");
            Require(signal.Correlation>=.94 && signal.Gain>=.25 && signal.Gain<=2 &&
                Rms(pcm,ch,start+.12,end-.12)>.015 && quiet<.012,
                "Audio waveform, level or channel mapping differs");
            results.Add(new { Channel=ch, signal.Correlation, signal.Gain,
                ExpectedStart=start,ExpectedEnd=end,ActualStart=outputEnvelope.Start,
                ActualEnd=outputEnvelope.End,QuietRms=quiet });
        }
        return results;
    }

    internal static async Task<string> FileHashAsync(string path,CancellationToken token)
    {
        await using var input=File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input,token));
    }

    internal static async Task<Dictionary<string,string>> NativeHashesAsync(CancellationToken token)
    {
        var hashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        string folder=Path.Combine(AppContext.BaseDirectory,"gpu-native");
        if(!Directory.Exists(folder))return hashes;
        foreach(var path in Directory.EnumerateFiles(folder).Where(p =>
            p.EndsWith(".dll",StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(p)=="FFMPEG_GPU_SHARED_VERSION.txt").OrderBy(p=>p,StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            hashes[Path.GetFileName(path)]=await FileHashAsync(path,token);
        }
        return hashes;
    }

    internal static object GpuInventory()
    {
        if(!OperatingSystem.IsWindows())return new { Status="Unavailable: not Windows" };
        try
        {
            // Enumerated Windows adapters/drivers, not a claim that every
            // listed adapter participated in the D3D11 audit.
            using var map=Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\VIDEO");
            var devices=new List<object>();
            foreach(var name in map?.GetValueNames()??Array.Empty<string>())
            {
                const string prefix=@"\Registry\Machine\";
                if(map!.GetValue(name) is not string key ||
                    !key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
                using var driver=Registry.LocalMachine.OpenSubKey(key[prefix.Length..]);
                if(driver is null)continue;
                devices.Add(new { Device=name, Description=driver.GetValue("DriverDesc")?.ToString(),
                    Adapter=driver.GetValue("HardwareInformation.AdapterString") is byte[] raw
                        ? Encoding.Unicode.GetString(raw).TrimEnd('\0') : driver.GetValue("HardwareInformation.AdapterString")?.ToString(),
                    DriverVersion=driver.GetValue("DriverVersion")?.ToString(),
                    DriverDate=driver.GetValue("DriverDate")?.ToString() });
            }
            return new { Status=devices.Count>0?"Enumerated; active adapter not inferred":"Unavailable: no device records",
                Devices=devices };
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {return new {Status="Unavailable: "+ex.Message};}
    }
}
