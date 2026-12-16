namespace CrypticVideo.Services;

/// <summary>Bounded bidirectional block-flow field for alpha warping. Unreliable
/// regions use the nearest independently inferred matte rather than ghosting.</summary>
internal static class SubjectMatteMotion
{
    private const int Side=DenseSubjectCodec.Side,Grid=10,Tile=32,Radius=32;
    internal readonly record struct Vector(float X,float Y,float Confidence);
    internal sealed class Field
    {
        private readonly Vector[] _forward,_backward;
        private readonly bool _cut;
        internal bool IsCut=>_cut;
        internal const int ByteCount=1+Grid*Grid*6*4;
        private Field(Vector[] forward,Vector[] backward,bool cut)
        {_forward=forward;_backward=backward;_cut=cut;}
        internal void Write(BinaryWriter writer)
        {
            writer.Write(_cut);
            foreach(var v in _forward.Concat(_backward))
            {writer.Write(v.X);writer.Write(v.Y);writer.Write(v.Confidence);}
        }
        internal static Field Read(BinaryReader reader)
        {
            var cut=reader.ReadBoolean();
            Vector[] ReadVectors()
            {
                var result=new Vector[Grid*Grid];
                for(int i=0;i<result.Length;i++)
                {
                    var x=reader.ReadSingle();var y=reader.ReadSingle();var c=reader.ReadSingle();
                    if(!float.IsFinite(x)||!float.IsFinite(y)||!float.IsFinite(c)||
                        Math.Abs(x)>Radius||Math.Abs(y)>Radius||c<0||c>1)
                        throw new InvalidDataException("Invalid matte flow vector.");
                    result[i]=new(x,y,c);
                }
                return result;
            }
            return new(ReadVectors(),ReadVectors(),cut);
        }
        private static Vector At(Vector[] field,float x,float y)
        {
            float gx=Math.Clamp((x-Tile*.5f)/Tile,0,Grid-1),gy=Math.Clamp((y-Tile*.5f)/Tile,0,Grid-1);
            int ix=(int)gx,iy=(int)gy,jx=Math.Min(ix+1,Grid-1),jy=Math.Min(iy+1,Grid-1);
            static Vector L(Vector a,Vector b,float t)=>new(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t,
                a.Confidence+(b.Confidence-a.Confidence)*t);
            return L(L(field[iy*Grid+ix],field[iy*Grid+jx],gx-ix),
                L(field[jy*Grid+ix],field[jy*Grid+jx],gx-ix),gy-iy);
        }
        private static float Sample(byte[] plane,float x,float y)
        {
            if(x<0||y<0||x>Side-1||y>Side-1)return 0;
            int ix=(int)x,iy=(int)y,jx=Math.Min(ix+1,Side-1),jy=Math.Min(iy+1,Side-1);
            float tx=x-ix,ty=y-iy;
            return (plane[iy*Side+ix]*(1-tx)+plane[iy*Side+jx]*tx)*(1-ty)+
                (plane[jy*Side+ix]*(1-tx)+plane[jy*Side+jx]*tx)*ty;
        }
        internal byte[] Warp(byte[] first,byte[] second,double phase)
        {
            if(_cut)return phase<.5?first:second;
            float t=(float)phase;
            var output=new byte[Side*Side];
            for(int y=0;y<Side;y++)for(int x=0;x<Side;x++)
            {
                var f=At(_forward,x,y);var b=At(_backward,x,y);
                float ax=x-t*f.X,ay=y-t*f.Y,bx=x-(1-t)*b.X,by=y-(1-t)*b.Y;
                f=At(_forward,ax,ay);b=At(_backward,bx,by);
                ax=x-t*f.X;ay=y-t*f.Y;bx=x-(1-t)*b.X;by=y-(1-t)*b.Y;
                var rf=At(_backward,ax+f.X,ay+f.Y);var rb=At(_forward,bx+b.X,by+b.Y);
                float wa=(1-t)*f.Confidence*Math.Clamp(1-(Math.Abs(f.X+rf.X)+Math.Abs(f.Y+rf.Y))/8,0,1);
                float wb=t*b.Confidence*Math.Clamp(1-(Math.Abs(b.X+rb.X)+Math.Abs(b.Y+rb.Y))/8,0,1);
                float value=wa+wb<.08f?(t<.5f?first:second)[y*Side+x]:
                    (wa*Sample(first,ax,ay)+wb*Sample(second,bx,by))/(wa+wb);
                output[y*Side+x]=(byte)Math.Clamp((int)MathF.Round(value),0,255);
            }
            return output;
        }
        internal static Field Create(Vector[] forward,Vector[] backward,bool cut)=>new(forward,backward,cut);
    }
    internal static Field Estimate(byte[] first,byte[] second,CancellationToken token,NativeOpticalFlowTracker? tracker=null)
    {
        if(first.Length!=Side*Side*3||second.Length!=first.Length)throw new ArgumentException("Invalid RGB flow frames.");
        static byte[] Luma(byte[] rgb)
        {
            var result=new byte[512*288];
            for(int y=0;y<288;y++)for(int x=0;x<512;x++)
            {
                int at=(Math.Min(Side-1,y*Side/288)*Side+Math.Min(Side-1,x*Side/512))*3;
                result[y*512+x]=(byte)((77*rgb[at]+150*rgb[at+1]+29*rgb[at+2])>>8);
            }
            return result;
        }
        var lumaA=tracker is null?null:Luma(first);
        var lumaB=tracker is null?null:Luma(second);
        Vector[] Match(byte[] a,byte[] b,byte[]? grayA,byte[]? grayB)
        {
            var result=new Vector[Grid*Grid];
            for(int gy=0;gy<Grid;gy++)for(int gx=0;gx<Grid;gx++)
            {
                token.ThrowIfCancellationRequested();
                int x=gx*Tile+Tile/2,y=gy*Tile+Tile/2,bx=0,by=0;
                double best=double.PositiveInfinity,error=1;
                void Try(int dx,int dy)
                {
                    if(Math.Abs(dx)>Radius||Math.Abs(dy)>Radius)return;
                    int sum=0,n=0;
                    for(int oy=-12;oy<=12;oy+=6)for(int ox=-12;ox<=12;ox+=6)
                    {
                        int ax=x+ox,ay=y+oy,cx=ax+dx,cy=ay+dy;
                        if(cx<0||cx>=Side||cy<0||cy>=Side){sum+=765;n+=3;continue;}
                        for(int c=0;c<3;c++)
                        {sum+=Math.Abs(a[(ay*Side+ax)*3+c]-b[(cy*Side+cx)*3+c]);n++;}
                    }
                    double mean=sum/(255.0*n),score=mean+.0002*(Math.Abs(dx)+Math.Abs(dy));
                    if(score<best){best=score;error=mean;bx=dx;by=dy;}
                }
                Try(0,0);
                if(tracker is not null && grayA is not null && grayB is not null &&
                    tracker.Seed(grayA,grayB,x*512.0/Side,y*288.0/Side) is { } seed)
                {
                    int sx=(int)Math.Round(seed.X*Side/512-x),sy=(int)Math.Round(seed.Y*Side/288-y);
                    for(int dy=-2;dy<=2;dy++)for(int dx=-2;dx<=2;dx++)Try(sx+dx,sy+dy);
                }
                for(int dy=-Radius;dy<=Radius;dy+=4)for(int dx=-Radius;dx<=Radius;dx+=4)Try(dx,dy);
                int px=bx,py=by;
                for(int dy=-3;dy<=3;dy++)for(int dx=-3;dx<=3;dx++)Try(px+dx,py+dy);
                result[gy*Grid+gx]=new(bx,by,(float)Math.Clamp(1-5*error,0,1));
            }
            return result;
        }
        var forward=Match(first,second,lumaA,lumaB);var backward=Match(second,first,lumaB,lumaA);
        bool cut=forward.Count(v=>v.Confidence<.2f)>Grid*Grid*.65 &&
            backward.Count(v=>v.Confidence<.2f)>Grid*Grid*.65;
        return Field.Create(forward,backward,cut);
    }
}
