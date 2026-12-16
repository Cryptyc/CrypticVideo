using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded compressed 320x320 alpha samples. Render retains two decoded planes.</summary>
internal static class DenseSubjectCodec
{
    internal const int Side=320, Pixels=Side*Side, MaxFrames=512, MaxChars=4*1024*1024;
    private sealed record Entry(double Time,byte[] Compressed,SubjectMatteMotion.Field? Motion);
    private sealed record Bank(Entry[] Entries);
    private static readonly ConditionalWeakTable<DenseSubjectMatte,Bank> Banks=new();
    internal sealed class Writer : IDisposable
    {
        private readonly MemoryStream _stream=new();
        private readonly BinaryWriter _writer;
        private int _count;
        private double _last=-1;
        internal Writer()
        {
            _writer=new BinaryWriter(_stream);
            _writer.Write(0x324d5643);_writer.Write(0);
        }
        internal void Add(double time,byte[] alpha,SubjectMatteMotion.Field? motion=null)
        {
            if(!double.IsFinite(time)||time<0||time<=_last||alpha.Length!=Pixels||_count>=MaxFrames||(_count==0&&motion is not null))
                throw new InvalidOperationException("Invalid dense matte sample.");
            var buffer=new byte[BrotliEncoder.GetMaxCompressedLength(Pixels)];
            if(!BrotliEncoder.TryCompress(alpha,buffer,out int bytes,quality:3,window:18))
                throw new InvalidOperationException("Cannot compress dense matte.");
            if((_stream.Length+13+bytes+(motion is null?0:SubjectMatteMotion.Field.ByteCount)+2)/3*4>MaxChars)
                throw new InvalidOperationException("Dense matte storage budget exceeded. Split clip or use polygon roto.");
            _writer.Write(time);_writer.Write(bytes);_writer.Write(buffer,0,bytes);
            _writer.Write(motion is not null);
            motion?.Write(_writer);
            _last=time;_count++;
        }
        internal DenseSubjectMatte Finish()
        {
            if(_count==0)throw new InvalidOperationException("No matte samples.");
            _stream.Position=4;_writer.Write(_count);_writer.Flush();
            return new(Convert.ToBase64String(_stream.ToArray()));
        }
        public void Dispose(){_writer.Dispose();_stream.Dispose();}
    }
    private static Bank Read(DenseSubjectMatte matte)
    {
        if(matte.Data is not {Length:>0 and <=MaxChars})
            throw new InvalidDataException("Invalid dense matte size.");
        using var stream=new MemoryStream(Convert.FromBase64String(matte.Data),false);
        using var reader=new BinaryReader(stream);
        var magic=reader.ReadInt32();
        if(magic!=0x314d5643 && magic!=0x324d5643)throw new InvalidDataException("Unknown dense matte format.");
        var count=reader.ReadInt32();
        if(count is <1 or >MaxFrames)throw new InvalidDataException("Invalid dense matte frame count.");
        var entries=new Entry[count];var last=-1.0;var scratch=new byte[Pixels];
        for(int i=0;i<count;i++)
        {
            var time=reader.ReadDouble();var bytes=reader.ReadInt32();
            if(!double.IsFinite(time)||time<0||time<=last||time>86400||
                bytes<=0||bytes>BrotliEncoder.GetMaxCompressedLength(Pixels)||bytes>stream.Length-stream.Position)
                throw new InvalidDataException("Invalid dense matte entry.");
            var compressed=reader.ReadBytes(bytes);
            Decode(compressed,scratch);
            var motion=magic==0x324d5643 && reader.ReadBoolean()?SubjectMatteMotion.Field.Read(reader):null;
            if(i==0 && motion is not null)throw new InvalidDataException("Unexpected first-frame motion.");
            entries[i]=new(time,compressed,motion);last=time;
        }
        if(stream.Position!=stream.Length)throw new InvalidDataException("Trailing matte bytes.");
        return new(entries);
    }
    private static void Decode(byte[] compressed,byte[] output)
    {
        using var decoder=new BrotliDecoder();
        if(decoder.Decompress(compressed,output,out int consumed,out int written)!=OperationStatus.Done||
            consumed!=compressed.Length||written!=Pixels)
            throw new InvalidDataException("Malformed dense matte plane.");
    }
    internal static bool Valid(DenseSubjectMatte matte)
    {
        if(!double.IsFinite(matte.Offset)||Math.Abs(matte.Offset)>86400)return false;
        try{_=Banks.GetValue(matte,Read);return true;}
        catch(Exception ex) when(ex is IOException or InvalidDataException or FormatException or ArgumentException){return false;}
    }
    internal static int Count(DenseSubjectMatte matte)=>Banks.GetValue(matte,Read).Entries.Length;
    internal static double[] Times(DenseSubjectMatte matte)=>Banks.GetValue(matte,Read).Entries.Select(e=>e.Time).ToArray();
    internal static bool IsLegacy(DenseSubjectMatte matte)=>matte.MediaId is null && matte.SourceStart is null && matte.AnalyzedDuration is null && matte.AnalysisRate is null;
    // Legacy projects never recorded the original source range. Bind only the
    // currently retained interval if its samples can plausibly cover it.
    // Do not infer extra coverage or accept partially populated provenance.
    internal static DenseSubjectMatte? BindLegacy(DenseSubjectMatte matte,string media,double sourceIn,double duration,bool still,
        bool remapped,bool stabilized,double fps)
    {
        if(!IsLegacy(matte) || remapped || stabilized || string.IsNullOrEmpty(media) ||
            !Valid(matte) || !double.IsFinite(sourceIn) || !double.IsFinite(duration) ||
            !double.IsFinite(fps) || fps<=0 || duration<=0 || matte.Offset<0 || sourceIn<matte.Offset)return null;
        var rate=SequenceFrameRate.Nearest(fps);
        if(rate is null)return null;
        var bound=matte with { MediaId=media,SourceStart=still?sourceIn:sourceIn-matte.Offset,
            AnalyzedDuration=matte.Offset+duration,AnalysisRate=rate };
        return SourceCompatible(bound,media,sourceIn,duration,still,remapped,stabilized)?bound:null;
    }
    // Intermediate draft projects had source provenance but no analysis rate.
    // Prefer the current project rate; if it changed, use a supported rate
    // only when every stored timestamp lies on that lattice.
    internal static DenseSubjectMatte? UpgradeRate(DenseSubjectMatte matte,string media,double sourceIn,double duration,
        bool still,bool remapped,bool stabilized,double fps)
    {
        if(matte.AnalysisRate is not null)return null;
        if(IsLegacy(matte))return BindLegacy(matte,media,sourceIn,duration,still,remapped,stabilized,fps);
        var preferred=SequenceFrameRate.Nearest(fps);
        foreach(var rate in SequenceFrameRate.Standard.OrderBy(r=>r==preferred?0:1).ThenByDescending(r=>r.Value))
        {
            var bound=matte with { AnalysisRate=rate };
            if(SourceCompatible(bound,media,sourceIn,duration,still,remapped,stabilized))return bound;
        }
        return null;
    }
    private static bool CoversAnalysis(DenseSubjectMatte matte,bool still)
    {
        if(matte.AnalysisRate is not { IsValid:true } rate ||
            matte.AnalyzedDuration is not double duration || !double.IsFinite(duration) || duration<=0)return false;
        var entries=Banks.GetValue(matte,Read).Entries;
        const double epsilon=1e-6;
        if(Math.Abs(entries[0].Time)>epsilon)return false;
        if(still)return entries.Length==1;
        if(duration>SubjectRotoscopeService.MaxSeconds+epsilon)return false;
        foreach(var entry in entries)
        {
            double frame=entry.Time*rate.Value;
            if(Math.Abs(frame-Math.Round(frame))>epsilon)return false;
        }
        // Last recorded frame covers at most one frame period after its PTS.
        // A migrated/split bank may contain additional samples after the
        // declared retained interval; never infer coverage past the bank.
        return duration<=entries[^1].Time+1/rate.Value+epsilon;
    }
    internal static bool SourceCompatible(DenseSubjectMatte matte,string media,double sourceIn,double duration,bool still,
        bool remapped,bool stabilized)
    {
        if(remapped || stabilized || string.IsNullOrEmpty(media) || !double.IsFinite(sourceIn) || sourceIn<0 ||
            !double.IsFinite(duration) || duration<=0 || !Valid(matte))return false;
        if(matte.MediaId is null || matte.SourceStart is null || matte.AnalyzedDuration is null || !CoversAnalysis(matte,still))return false;
        return matte.MediaId==media && double.IsFinite(matte.SourceStart.Value) && matte.SourceStart.Value>=0 &&
            double.IsFinite(matte.AnalyzedDuration.Value) && matte.AnalyzedDuration.Value>0 &&
            (still ? Math.Abs(sourceIn-matte.SourceStart.Value)<1e-6 :
                Math.Abs(sourceIn-(matte.SourceStart.Value+matte.Offset))<1e-6 &&
                matte.Offset>=-1e-6 && matte.Offset+duration<=matte.AnalyzedDuration.Value+1e-6);
    }
    internal readonly record struct Witness(double Time,double Score,bool Cut);
    internal static IEnumerable<Witness> ParityWitnesses(DenseSubjectMatte matte)
    {
        var entries=Banks.GetValue(matte,Read).Entries;
        var a=new byte[Pixels];var b=new byte[Pixels];
        Decode(entries[0].Compressed,a);
        yield return new(entries[0].Time-matte.Offset,1,false);
        for(int i=1;i<entries.Length;i++)
        {
            Decode(entries[i].Compressed,b);
            long delta=0;
            for(int j=0;j<Pixels;j++)delta+=Math.Abs(a[j]-b[j]);
            double change=delta/(255.0*Pixels);
            bool cut=entries[i].Motion?.IsCut==true;
            double begin=entries[i-1].Time-matte.Offset,end=entries[i].Time-matte.Offset;
            yield return new(end,change,cut);
            yield return new((begin+end)*.5,change+.01,cut);
            (a,b)=(b,a);
        }
    }
    internal static IEnumerable<double> ParityTimes(DenseSubjectMatte matte)
    {
        var entries=Banks.GetValue(matte,Read).Entries;
        for(int i=0;i<entries.Length;i++)
        {
            yield return entries[i].Time-matte.Offset;
            if(i>0)yield return (entries[i-1].Time+entries[i].Time)*.5-matte.Offset;
        }
    }
    internal sealed class Sampler
    {
        private readonly Entry[] _entries;
        private readonly double _offset;
        private byte[] _a=new byte[Pixels],_b=new byte[Pixels];
        private int _i=-1,_j=-1;
        private double _phase;
        private byte[]? _warped;
        private double _lastTime=double.NaN;
        internal Sampler(DenseSubjectMatte matte)
        { _entries=Banks.GetValue(matte,Read).Entries;_offset=matte.Offset; }
        internal void At(double time)
        {
            time+=_offset;
            if(time==_lastTime)return;
            _lastTime=time;
            int lo=0,hi=_entries.Length-1;
            while(lo<hi){int mid=(lo+hi)/2;if(_entries[mid].Time<time)lo=mid+1;else hi=mid;}
            int j=lo,i=Math.Max(0,j-1);
            if(time>=_entries[^1].Time)i=j=_entries.Length-1;
            if(time<=_entries[0].Time)i=j=0;
            if(_j==i && _i!=i){(_a,_b)=(_b,_a);(_i,_j)=(_j,_i);}
            if(_i!=i){Decode(_entries[i].Compressed,_a);_i=i;}
            if(_j!=j){Decode(_entries[j].Compressed,_b);_j=j;}
            _phase=i==j?0:Math.Clamp((time-_entries[i].Time)/(_entries[j].Time-_entries[i].Time),0,1);
            _warped=null;
            if(i!=j && _phase>0 && _phase<1 && _entries[j].Motion is { } motion)
                _warped=motion.Warp(_a,_b,_phase);
        }
        // Preserve linear interpolation to 16 bits before GPU bilinear sampling.
        internal void CopyPlane16(Span<ushort> destination)
        {
            if(destination.Length!=Pixels || _i<0)throw new ArgumentException("Unprepared dense alpha plane.");
            for(int i=0;i<Pixels;i++)
                destination[i]=(ushort)Math.Clamp((int)Math.Round(257*(_warped is { } p?p[i]:
                    _a[i]*(1-_phase)+_b[i]*_phase)),0,65535);
        }
        internal float Coverage(double u,double v)
        {
            double x=Math.Clamp(u*Side-.5,0,Side-1),y=Math.Clamp(v*Side-.5,0,Side-1);
            int x0=(int)x,y0=(int)y,x1=Math.Min(x0+1,Side-1),y1=Math.Min(y0+1,Side-1);
            double Sample(byte[] p)
            {
                double tx=x-x0,ty=y-y0;
                return (p[y0*Side+x0]*(1-tx)+p[y0*Side+x1]*tx)*(1-ty)+
                    (p[y1*Side+x0]*(1-tx)+p[y1*Side+x1]*tx)*ty;
            }
            return (float)((_warped is { } warped?Sample(warped):Sample(_a)*(1-_phase)+Sample(_b)*_phase)/255);
        }
    }
    // Do not normalize independently per frame: preserve empty foreground.
    internal static byte[] FromPrediction(float[] values)
    {
        if(values.Length!=Pixels||values.Any(v=>!float.IsFinite(v)||v<-.001f||v>1.001f))
            throw new InvalidOperationException("Dense matte requires a sigmoid probability model in [0,1].");
        return values.Select(v=>(byte)Math.Clamp((int)Math.Round(v*255),0,255)).ToArray();
    }
}
