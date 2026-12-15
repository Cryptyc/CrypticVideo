using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Immutable ordered advanced grade descriptors. LUT resources are
/// staged by content digest, never passed as user-controlled native paths.
/// The experiment is explicitly opt-in and delivery parity is mandatory.</summary>
internal static class NativeAdvancedGrade
{
    internal static bool Enabled => string.Equals(Environment.GetEnvironmentVariable(
        "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ADVANCED_GRADING"), "1", StringComparison.Ordinal);

    internal static bool HasAdvanced(ColorGrade g) => g.Enabled &&
        (!(g.Wheels?.IsNeutral ?? true) || !(g.Curves?.IsNeutral ?? true) || !string.IsNullOrEmpty(g.CubeLutPath));

    internal static int StageCount(ColorGrade g) => !g.Enabled ? 0 :
        (g.Wheels is { IsNeutral:false } ? 1 : 0) + (g.Curves is { IsNeutral:false } ? 1 : 0) +
        SecondaryColourSlots.Active(g).Count() + (string.IsNullOrEmpty(g.CubeLutPath) ? 0 : 1);

    internal static Vector3 Balance(ColorWheelValue w) => new(
        (float)(w.Level*.18+w.X*.33),
        (float)(w.Level*.18+(-w.X*.5+w.Y*.8660254)*.33),
        (float)(w.Level*.18+(-w.X*.5-w.Y*.8660254)*.33));

    internal static GpuOrderedEffect Wheels(ThreeWayWheels w)
    {
        var gain=Balance(w.Get(2));
        return new GpuOrderedEffect { Value=new Vector4(33,1,0,0),
            First=new Vector4(Balance(w.Get(0)),0), Second=new Vector4(Balance(w.Get(1)),0),
            Flags=new Vector4(0,gain.X,gain.Y,gain.Z) };
    }
    internal static GpuOrderedEffect Curves(RgbCurves c)
    {
        Vector3 Offsets(int channel) => new((float)c.Get(channel,0),(float)c.Get(channel,1),(float)c.Get(channel,2));
        var master=Offsets(0); var blue=Offsets(3);
        return new GpuOrderedEffect { Value=new Vector4(34,master.X,master.Y,master.Z),
            First=new Vector4(Offsets(1),0), Second=new Vector4(Offsets(2),0),
            Flags=new Vector4(0,blue.X,blue.Y,blue.Z) };
    }

    internal static IEnumerable<GpuOrderedEffect> Stages(ColorGrade g, double strength,
        IReadOnlyDictionary<string,GpuOrderedEffect>? luts)
    {
        if (!g.Enabled || strength<=0) yield break;
        // The reference Look scales primaries and secondaries, but not
        // curves/wheels/LUT, for every strictly positive strength.
        if (g.Wheels is { IsNeutral:false } wheels) yield return Wheels(wheels);
        if (g.Curves is { IsNeutral:false } curves) yield return Curves(curves);
        foreach (var q in SecondaryColourSlots.Active(g))
        {
            var scaled=q with { HueShift=q.HueShift*strength, SaturationScale=1+(q.SaturationScale-1)*strength,
                LightnessShift=q.LightnessShift*strength };
            if (!scaled.IsNeutral)yield return GpuCompositePlan.NativeSecondaryDescriptor(scaled);
        }
        if (!string.IsNullOrEmpty(g.CubeLutPath))
        {
            if (luts is null || !luts.TryGetValue(g.CubeLutPath,out var lut))
                throw new NotSupportedException("Native LUT was not staged by the immutable plan.");
            yield return lut;
        }
    }

    // The native shader currently implements the standard [0,1] domain.
    // Custom-domain/1D LUTs remain in the canonical software backend.
    internal static GpuOrderedEffect StageLut(string path)
    {
        const int maxBytes=32*1024*1024;
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (stream.Length<=0 || stream.Length>maxBytes ||
            !Path.GetExtension(path).Equals(".cube",StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Unsupported native LUT file.");
        using var reader=new StreamReader(stream);
        int size=0,rows=0;
        using var payload=new MemoryStream();
        using var writer=new BinaryWriter(payload);
        string? line;
        static float Number(string text) => float.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var v) &&
            float.IsFinite(v) ? v : throw new NotSupportedException("Invalid native LUT number.");
        while ((line=reader.ReadLine()) is not null)
        {
            var hash=line.IndexOf('#'); if(hash>=0)line=line[..hash];
            var parts=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==0 || parts[0]=="TITLE")continue;
            if(parts[0]=="DOMAIN_MIN" || parts[0]=="DOMAIN_MAX")
            {
                float expected=parts[0]=="DOMAIN_MIN"?0:1;
                if(parts.Length!=4 || parts.Skip(1).Any(v=>Number(v)!=expected))
                    throw new NotSupportedException("Custom LUT domains require software rendering.");
                continue;
            }
            if(parts[0]=="LUT_3D_SIZE")
            {
                if(size!=0 || parts.Length!=2 || !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out size) ||
                    size is <2 or >64)throw new NotSupportedException("Invalid native 3D LUT size.");
                continue;
            }
            if(size==0 || parts.Length!=3 || ++rows>size*size*size)
                throw new NotSupportedException("Invalid native 3D LUT row.");
            foreach(var part in parts)
            {
                float v=Number(part);
                if(v< -2 || v>2)throw new NotSupportedException("Native LUT sample is out of bounds.");
                writer.Write(v);
            }
            writer.Write(1f);
        }
        if(size==0 || rows!=size*size*size)throw new NotSupportedException("Incomplete native 3D LUT.");
        writer.Flush();
        var bytes=payload.ToArray();
        var digest=SHA256.HashData(bytes);
        var key=Convert.ToHexString(digest.AsSpan(0,16));
        var directory=Path.Combine(Path.GetTempPath(),"CrypticVideo","NativeGradeLuts");
        Directory.CreateDirectory(directory);
        var destination=Path.Combine(directory,key+".rgba32");
        if (!File.Exists(destination))
        {
            var temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllBytes(temporary,bytes);
                try { File.Move(temporary,destination); }
                catch(IOException) when(File.Exists(destination)) { }
            }
            finally { if(File.Exists(temporary))File.Delete(temporary); }
        }
        // Encode a 128-bit SHA-256 prefix as eight exact unsigned 16-bit
        // numeric lanes (no NaNs in the shader/managed wire representation).
        float Word(int n) => digest[n*2]*256+digest[n*2+1];
        return new GpuOrderedEffect { Value=new Vector4(35,size,0,0),
            First=new Vector4(Word(0),Word(1),Word(2),Word(3)),
            Second=new Vector4(Word(4),Word(5),Word(6),Word(7)) };
    }
}
