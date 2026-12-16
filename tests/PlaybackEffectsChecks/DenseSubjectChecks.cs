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
        var cropped=mask.Crop(.5,1);
        var raster=new SoftwareMaskRasterizer(new(new[]{cropped},0,8,false,320,new(4,4,SequenceFrameRate.Fps30,.5)));
        raster.BeginFrame(0);var row=new byte[4];raster.Row(0,row);
        if(row.Any(v=>Math.Abs(v-128)>1))throw new InvalidOperationException("Dense mask crop/interpolation");
        var inverted=new SoftwareMaskRasterizer(new(new[]{mask with {Inverted=true}},0,10,false,320,new(4,4,SequenceFrameRate.Fps30,1)));
        inverted.BeginFrame(0);var hdr=new byte[8];inverted.Row(0,hdr);
        if(Math.Abs((hdr[0]+256*hdr[1])-766)>2)throw new InvalidOperationException("Dense HDR invert");
        var json=CompactProjectMaskConverter.Encode(mask);
        var restored=System.Text.Json.JsonSerializer.Deserialize<ClipMask>(json,CompactProjectMaskConverter.DocumentOptions);
        if(restored?.DenseMatte!=matte)throw new InvalidOperationException("Dense project roundtrip");
    }
}
