using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent CPU motion-compensated interpolation of planar
/// high-bit-depth YUV. Motion estimation uses luma, but warping never
/// quantizes any source plane to eight bits. The bracket reader retains
/// only two decoded rasters and one destination raster.</summary>
internal static class HighPrecisionOpticalFlow
{
    internal readonly record struct Raster(int Width,int Height,int ChromaX,int ChromaY,int Bits)
    {
        internal int ChromaWidth=>(Width+ChromaX-1)/ChromaX;
        internal int ChromaHeight=>(Height+ChromaY-1)/ChromaY;
        internal int Samples=>checked(Width*Height+2*ChromaWidth*ChromaHeight);
        internal static Raster From(int width,int height,string format)
        {
            int bits=format.EndsWith("10le",StringComparison.Ordinal)?10:
                format.EndsWith("12le",StringComparison.Ordinal)?12:
                format.EndsWith("16le",StringComparison.Ordinal)?16:0;
            if(bits==0 || width<=0 || height<=0 || !format.StartsWith("yuv",StringComparison.Ordinal))
                throw new NotSupportedException("Unsupported precision-preserving motion format.");
            return new(width,height,format.Contains("444",StringComparison.Ordinal)?1:2,
                format.Contains("420",StringComparison.Ordinal)?2:1,bits);
        }
    }
    private const int Tile=32,Radius=64;
    private readonly record struct Vector(float X,float Y,float Error);
    internal sealed class Pair
    {
        private readonly ushort[] _first,_second;
        private readonly Raster _raster;
        private readonly int _gw,_gh;
        private readonly Vector[] _forward,_backward;
        private readonly bool _cut;
        internal Pair(ushort[] first,ushort[] second,Raster raster,CancellationToken token)
        {
            if(first.Length!=raster.Samples || second.Length!=first.Length)throw new ArgumentException("Invalid optical flow raster.");
            _first=first;_second=second;_raster=raster;
            _gw=(raster.Width+Tile-1)/Tile;_gh=(raster.Height+Tile-1)/Tile;
            _forward=Estimate(first,second,token);_backward=Estimate(second,first,token);
            // A cut can be chroma-only (identical luma with different hue).
            // Test each plane on its own sampling grid, compensating motion
            // before classification so ordinary translating colour is not a cut.
            int offset=0;
            bool cut=false;
            double peak=(1<<raster.Bits)-1;
            for(int plane=0;plane<3;plane++)
            {
                int sx=plane==0?1:raster.ChromaX,sy=plane==0?1:raster.ChromaY;
                int w=plane==0?raster.Width:raster.ChromaWidth,h=plane==0?raster.Height:raster.ChromaHeight;
                double raw=0,residual=0;int bad=0,n=0;
                for(int y=0;y<8;y++)for(int x=0;x<8;x++)
                {
                    int px=Math.Min(w-1,(2*x+1)*w/16),py=Math.Min(h-1,(2*y+1)*h/16);
                    var v=Field(_forward,px*sx,py*sy);
                    double value=first[offset+py*w+px];
                    raw+=Math.Abs(value-second[offset+py*w+px])/peak;
                    double e=Math.Abs(value-Sample(second,offset,w,h,px+v.X/sx,py+v.Y/sy))/peak;
                    residual+=e;if(e>.18)bad++;n++;
                }
                cut|=raw/n>.20 && residual/n>.16 && bad/(double)n>.55;
                offset+=w*h;
            }
            _cut=cut;
        }
        private Vector[] Estimate(ushort[] a,ushort[] b,CancellationToken token)
        {
            var output=new Vector[_gw*_gh];int w=_raster.Width,h=_raster.Height,peak=(1<<_raster.Bits)-1;
            Parallel.For(0,_gh,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=2},gy=>
            {
                for(int gx=0;gx<_gw;gx++)
                {
                    int x=Math.Min(w-1,gx*Tile+Tile/2),y=Math.Min(h-1,gy*Tile+Tile/2);
                    int bx=0,by=0;double best=double.PositiveInfinity,bestError=1;
                    void Candidate(int dx,int dy)
                    {
                        if(Math.Abs(dx)>Radius || Math.Abs(dy)>Radius)return;
                        long error=0;int samples=0;
                        for(int oy=-12;oy<=12;oy+=8)for(int ox=-12;ox<=12;ox+=8)
                        {
                            int ax=Math.Clamp(x+ox,0,w-1),ay=Math.Clamp(y+oy,0,h-1),cx=ax+dx,cy=ay+dy;
                            error+=cx<0 || cx>=w || cy<0 || cy>=h?peak:Math.Abs((int)a[ay*w+ax]-b[cy*w+cx]);
                            samples++;
                        }
                        double mean=error/(double)(samples*peak),score=mean+.00012*(Math.Abs(dx)+Math.Abs(dy));
                        if(score<best){best=score;bestError=mean;bx=dx;by=dy;}
                    }
                    Candidate(0,0);
                    for(int dy=-4;dy<=4;dy++)for(int dx=-4;dx<=4;dx++)Candidate(dx,dy);
                    for(int dy=-Radius;dy<=Radius;dy+=8)for(int dx=-Radius;dx<=Radius;dx+=8)Candidate(dx,dy);
                    for(int step=4;step>=1;step/=2)
                    {
                        int cx=bx,cy=by;
                        for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++)Candidate(cx+dx*step,cy+dy*step);
                    }
                    output[gy*_gw+gx]=new(bx,by,(float)bestError);
                }
            });
            return output;
        }
        private Vector Field(Vector[] field,float x,float y)
        {
            float gx=Math.Clamp((x-Tile/2)/Tile,0,_gw-1),gy=Math.Clamp((y-Tile/2)/Tile,0,_gh-1);
            int x0=(int)gx,y0=(int)gy,x1=Math.Min(x0+1,_gw-1),y1=Math.Min(y0+1,_gh-1);
            float tx=gx-x0,ty=gy-y0;
            Vector Lerp(Vector a,Vector b,float t)=>new(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t,a.Error+(b.Error-a.Error)*t);
            return Lerp(Lerp(field[y0*_gw+x0],field[y0*_gw+x1],tx),
                Lerp(field[y1*_gw+x0],field[y1*_gw+x1],tx),ty);
        }
        private static float Sample(ushort[] frame,int offset,int w,int h,float x,float y)
        {
            x=Math.Clamp(x,0,w-1);y=Math.Clamp(y,0,h-1);
            int x0=(int)x,y0=(int)y,x1=Math.Min(x0+1,w-1),y1=Math.Min(y0+1,h-1);
            float tx=x-x0,ty=y-y0;
            float a=frame[offset+y0*w+x0]*(1-tx)+frame[offset+y0*w+x1]*tx;
            float b=frame[offset+y1*w+x0]*(1-tx)+frame[offset+y1*w+x1]*tx;
            return a*(1-ty)+b*ty;
        }
        internal void Synthesize(double phase,ushort[] output,CancellationToken token)
        {
            if(!double.IsFinite(phase) || phase<0 || phase>1 || output.Length!=_raster.Samples)
                throw new ArgumentException("Invalid high precision phase.");
            if(phase<=1e-7 || phase>=1-1e-7 || _cut)
            {
                Array.Copy(phase<.5?_first:_second,output,output.Length);return;
            }
            float t=(float)phase;
            int offset=0;
            for(int plane=0;plane<3;plane++)
            {
                int sx=plane==0?1:_raster.ChromaX,sy=plane==0?1:_raster.ChromaY;
                int w=plane==0?_raster.Width:_raster.ChromaWidth,h=plane==0?_raster.Height:_raster.ChromaHeight;
                int start=offset,peak=(1<<_raster.Bits)-1;
                Parallel.For(0,h,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=2},y=>
                {
                    for(int x=0;x<w;x++)
                    {
                        float px=x*sx,py=y*sy;
                        var f=Field(_forward,px,py);var b=Field(_backward,px,py);
                        float ax=px-t*f.X,ay=py-t*f.Y,bx=px-(1-t)*b.X,by=py-(1-t)*b.Y;
                        f=Field(_forward,ax,ay);b=Field(_backward,bx,by);
                        ax=px-t*f.X;ay=py-t*f.Y;bx=px-(1-t)*b.X;by=py-(1-t)*b.Y;
                        var invA=Field(_backward,ax+f.X,ay+f.Y);var invB=Field(_forward,bx+b.X,by+b.Y);
                        float Reliability(Vector a,Vector inverse)=>Math.Clamp(1-5*a.Error,0,1)*
                            Math.Clamp(1-(Math.Abs(a.X+inverse.X)+Math.Abs(a.Y+inverse.Y))/8,0,1);
                        float wa=ax>=0 && ay>=0 && ax<_raster.Width && ay<_raster.Height?Reliability(f,invA)*(1-t):0;
                        float wb=bx>=0 && by>=0 && bx<_raster.Width && by<_raster.Height?Reliability(b,invB)*t:0;
                        float value=wa+wb<.025f?(t<.5?_first:_second)[start+y*w+x]:
                            (wa*Sample(_first,start,w,h,ax/sx,ay/sy)+wb*Sample(_second,start,w,h,bx/sx,by/sy))/(wa+wb);
                        output[start+y*w+x]=(ushort)Math.Clamp((int)MathF.Round(value),0,peak);
                    }
                });
                offset+=w*h;
            }
        }
    }
    // framehash and rawvideo are tee outputs of the SAME rawvideo encoder:
    // exact integer PTS and byte count, no independent ffprobe/decode race.
    internal static void Reconstruct(string source,string timestamps,string destination,Raster raster,
        RenderClip clip,SequenceFrameRate rate,double seek,bool chronologicalReverse,bool certifiedEof,
        Action checkDisk,CancellationToken token)
    {
        using var pixels=File.OpenRead(source);
        using var pts=File.OpenText(timestamps);
        using var output=File.Create(destination);
        int bytes=checked(raster.Samples*2);var buffer=new byte[bytes];
        var first=new ushort[raster.Samples];var second=new ushort[raster.Samples];var result=new ushort[raster.Samples];
        double scale=double.NaN,previous=double.NegativeInfinity;
        double? Read(ushort[] frame)
        {
            for(string? line=pts.ReadLine();line is not null;line=pts.ReadLine())
            {
                if(line.StartsWith("#tb 0:",StringComparison.Ordinal))
                {
                    var ratio=line[6..].Trim().Split('/');
                    if(ratio.Length!=2 || !long.TryParse(ratio[0],out long n) || !long.TryParse(ratio[1],out long d) || n<=0 || d<=0)
                        throw new InvalidDataException("Invalid optical flow timebase.");
                    scale=n/(double)d;continue;
                }
                if(line.StartsWith('#') || string.IsNullOrWhiteSpace(line))continue;
                var fields=line.Split(',');
                if(fields.Length<6 || !long.TryParse(fields[2],NumberStyles.Integer,CultureInfo.InvariantCulture,out long stamp) ||
                    !int.TryParse(fields[4],NumberStyles.Integer,CultureInfo.InvariantCulture,out int size) || size!=bytes)
                    throw new InvalidDataException("Invalid optical flow timestamp sidecar.");
                double time=seek+stamp*scale;
                if(!double.IsFinite(time) || time<=previous)throw new InvalidDataException("Nonmonotonic optical flow source PTS.");
                previous=time;pixels.ReadExactly(buffer);Buffer.BlockCopy(buffer,0,frame,0,bytes);return time;
            }
            if(pixels.Position!=pixels.Length)throw new InvalidDataException("Optical flow raw/PTS count mismatch.");
            return null;
        }
        double lower=Read(first)??throw new InvalidDataException("Empty optical flow source.");
        double? upper=Read(second);
        Pair? pair=null;
        long count=SequenceTimecode.LastExclusive(clip.Duration,rate);
        for(long i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            long local=chronologicalReverse?count-1-i:i;
            double target=clip.TimeRemap.SourceAt(clip.SourceIn,SequenceTimecode.SecondsAt(local,rate));
            while(upper is {} u && u<target-1e-6)
            {
                (first,second)=(second,first);lower=u;upper=Read(second);pair=null;
            }
            if(target<lower-1e-6)throw new InvalidDataException("Optical flow source did not supply lower bracket.");
            if(Math.Abs(target-lower)<=1e-6)
                Array.Copy(first,result,result.Length);
            else if(upper is {} next && Math.Abs(target-next)<=1e-6)
                Array.Copy(second,result,result.Length);
            else if(upper is {} high && high>lower)
            {
                pair??=new Pair(first,second,raster,token);
                pair.Synthesize(Math.Clamp((target-lower)/(high-lower),0,1),result,token);
            }
            else if(certifiedEof)Array.Copy(first,result,result.Length);
            else throw new InvalidDataException("Optical flow source did not supply upper bracket.");
            Buffer.BlockCopy(result,0,buffer,0,bytes);output.Write(buffer);
            if((i&7)==0)checkDisk();
        }
        checkDisk();
    }
}
