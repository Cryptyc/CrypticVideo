using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;
internal static class DenseSubjectChecks
{
    internal static void Contracts()
    {
        using var writer=new DenseSubjectCodec.Writer();
        writer.Add(0,Enumerable.Repeat((byte)64,DenseSubjectCodec.Pixels).ToArray());
        writer.Add(1,Enumerable.Repeat((byte)192,DenseSubjectCodec.Pixels).ToArray());
        var matte=writer.Finish();
        var mask=new ClipMask("dense",ClipMaskShape.DenseSubject,Feather:0,DenseMatte:matte);
        if(!ClipMask.IsValid(mask,2)||ClipMask.IsValid(mask with {DenseMatte=new("garbage")},2))
            throw new InvalidOperationException("Dense mask validation");
        if(DenseSubjectCodec.Valid(new(Convert.ToBase64String(new byte[8]))))
            throw new InvalidOperationException("Invalid dense header accepted.");
        var bound=matte with { MediaId="media",SourceStart=10,AnalyzedDuration=1,AnalysisRate=SequenceFrameRate.Fps30 };
        if(!DenseSubjectCodec.SourceCompatible(bound,"media",10,1,false,false,false) ||
            DenseSubjectCodec.SourceCompatible(bound,"media",10.2,1,false,false,false) ||
            DenseSubjectCodec.SourceCompatible(bound,"media",10,2,false,false,false) ||
            DenseSubjectCodec.SourceCompatible(bound,"media",10,1,false,true,false) ||
            DenseSubjectCodec.SourceCompatible(bound,"media",10,1,false,false,true))
            throw new InvalidOperationException("Dense source mapping validation");
        if(DenseSubjectCodec.SourceCompatible(bound with { AnalyzedDuration=5 },"media",10,5,false,false,false) ||
            DenseSubjectCodec.SourceCompatible(bound with { AnalysisRate=null },"media",10,1,false,false,false))
            throw new InvalidOperationException("Dense bank coverage regression");
        if(DenseSubjectCodec.UpgradeRate(bound with { AnalysisRate=null },"media",10,1,false,false,false,30) is null)
            throw new InvalidOperationException("Draft matte rate migration regression");
        using(var stillWriter=new DenseSubjectCodec.Writer())
        {
            stillWriter.Add(0,new byte[DenseSubjectCodec.Pixels]);
            var still=stillWriter.Finish() with {MediaId="still",SourceStart=0,AnalyzedDuration=10,AnalysisRate=SequenceFrameRate.Fps30};
            if(!DenseSubjectCodec.SourceCompatible(still,"still",0,10,true,false,false) ||
                DenseSubjectCodec.SourceCompatible(still,"still",0,10,false,false,false))
                throw new InvalidOperationException("Still matte coverage regression");
        }
        var legacy=DenseSubjectCodec.BindLegacy(matte,"media",10,1,false,false,false,30);
        if(legacy is null || !DenseSubjectCodec.SourceCompatible(legacy,"media",10,1,false,false,false) ||
            DenseSubjectCodec.BindLegacy(matte,"media",10,3,false,false,false,30) is not null)
            throw new InvalidOperationException("Legacy source migration regression");
        var layers=new GpuLayerConstants[1];layers[0].Operation.Z=1;
        layers[0].MaskBank[0]=new System.Numerics.Vector4(4,0,0,1);
        GpuDenseMaskFrame.Attach(layers,new(){new(matte,.5)});
        var packet=NativeExportWorker.Frame(new[]{0d},layers);
        var received=new GpuLayerConstants[1];var times=new double[1];
        using(var input=new MemoryStream(packet))
        {
            NativeExportWorker.ReadFrame(input,times,received);
            if(!GpuDenseMaskFrame.Get(received,times)!.Pack().SequenceEqual(GpuDenseMaskFrame.Get(layers,new[]{0d})!.Pack()) ||
                input.Position!=input.Length)throw new InvalidOperationException("Dense worker roundtrip");
        }
        var cropped=mask.Crop(.5,1);
        var raster=new SoftwareMaskRasterizer(new(new[]{cropped},0,8,false,320,new(4,4,SequenceFrameRate.Fps30,.5)));
        raster.BeginFrame(0);var row=new byte[4];raster.Row(0,row);
        if(row.Any(v=>Math.Abs(v-128)>1))throw new InvalidOperationException("Dense mask crop/interpolation");
        var inverted=new SoftwareMaskRasterizer(new(new[]{mask with {Inverted=true}},0,10,false,320,new(4,4,SequenceFrameRate.Fps30,1)));
        inverted.BeginFrame(0);var hdr=new byte[8];inverted.Row(0,hdr);
        if(Math.Abs((hdr[0]+256*hdr[1])-766)>2)throw new InvalidOperationException("Dense HDR invert");
        var rgb=new byte[DenseSubjectCodec.Pixels*3];
        var field=SubjectMatteMotion.Estimate(rgb,rgb,CancellationToken.None);
        using(var motionWriter=new DenseSubjectCodec.Writer())
        {
            motionWriter.Add(0,Enumerable.Repeat((byte)64,DenseSubjectCodec.Pixels).ToArray());
            motionWriter.Add(1,Enumerable.Repeat((byte)192,DenseSubjectCodec.Pixels).ToArray(),field);
            var motionMatte=motionWriter.Finish();
            if(!DenseSubjectCodec.Valid(motionMatte))throw new InvalidOperationException("Motion matte validation");
            var sample=new DenseSubjectCodec.Sampler(motionMatte);sample.At(.5);
            if(Math.Abs(sample.Coverage(.5,.5)-128/255f)>.01f)
                throw new InvalidOperationException("Static flow alpha regression");
        }
        // Check known translation independently of the estimator.
        var vectors=Enumerable.Repeat(new SubjectMatteMotion.Vector(16,0,1),100).ToArray();
        var reverse=Enumerable.Repeat(new SubjectMatteMotion.Vector(-16,0,1),100).ToArray();
        var translation=SubjectMatteMotion.Field.Create(vectors,reverse,false);
        byte[] Bar(int left)
        {
            var plane=new byte[DenseSubjectCodec.Pixels];
            for(int y=80;y<240;y++)for(int x=left;x<left+32;x++)plane[y*320+x]=255;
            return plane;
        }
        var warped=translation.Warp(Bar(80),Bar(96),.5);
        if(warped[160*320+89]!=255||warped[160*320+81]!=0||warped[160*320+121]!=0)
            throw new InvalidOperationException("Motion compensated alpha translation");
        var json=CompactProjectMaskConverter.Encode(mask);
        var restored=System.Text.Json.JsonSerializer.Deserialize<ClipMask>(json,CompactProjectMaskConverter.DocumentOptions);
        if(restored?.DenseMatte!=matte)throw new InvalidOperationException("Dense project roundtrip");
    }
}
