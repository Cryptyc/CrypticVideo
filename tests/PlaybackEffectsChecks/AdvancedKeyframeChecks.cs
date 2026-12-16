using System.Diagnostics;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class AdvancedKeyframeChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Advanced keyframes: " + message);
    }

    // Real FFmpeg parser and pixel evaluation using the production expression
    // builders. Independent of GPU drivers or media assets.
    internal static async Task PixelsAsync(string ffmpeg)
    {
        var p=ClipKeyframeProperty.AdjustmentStrength;
        var clip=new TimelineClip {Duration=4,IsAdjustmentLayer=true};
        var keys=new[]{new ClipKeyframe(p,0,0,KeyframeEasing.Bezier)
            {BezierTimeOut=.08,BezierTimeIn=.92},new ClipKeyframe(p,4,1)};
        var effect=StackEffectRules.Create(StackEffectKind.Grayscale) with
        {
            AmountKeys=new[]{new StackAmountKeyframe(0,0,KeyframeEasing.Bezier)
                {CurveOut=.2,CurveIn=.7},new StackAmountKeyframe(4,1)}
        };
        async Task Check(string expression,Func<double,double> expected)
        {
            var info=new ProcessStartInfo(ffmpeg)
            {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
            foreach(var arg in new[]{"-v","error","-f","lavfi","-i",
                "nullsrc=s=4x4:r=10:d=4.1,geq=lum=0:cb=128:cr=128","-f","lavfi","-i",
                "nullsrc=s=4x4:r=10:d=4.1,geq=lum=255:cb=128:cr=128","-filter_complex",
                $"[0:v][1:v]blend=all_expr='A+(B-A)*({expression})'",
                "-pix_fmt","yuv420p","-f","rawvideo","-threads","1","-"})
                info.ArgumentList.Add(arg);
            using var process=Process.Start(info) ?? throw new InvalidOperationException("Cannot start FFmpeg.");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var output=new MemoryStream();
            var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardOutput.BaseStream.CopyToAsync(output,timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                Require(process.ExitCode==0,"FFmpeg failed: "+await stderr);
                var data=output.ToArray();
                Require(data.Length==41*24,"unexpected fixture frame count");
                for(var i=0;i<41;i++)
                {
                    var reference=255*expected(i/10d);
                    for(var j=0;j<16;j++) Require(Math.Abs(data[i*24+j]-reference)<=1.01,
                        $"FFmpeg curve pixel mismatch at frame {i}");
                }
            }
            finally {if(!process.HasExited)process.Kill(entireProcessTree:true);}
        }
        await Check(ClipEffectFilterBuilder.Curve(clip.GetEffects(),keys,p,"T"),
            t=>ClipKeyframeMath.EvaluateSorted(0,keys,t));
        await Check(StackEffectAutomation.Curve(effect),t=>StackEffectAutomation.Evaluate(effect,t));
        await Check(ClipEffectFilterBuilder.CachePerFrame(
            ClipEffectFilterBuilder.Curve(clip.GetEffects(),keys,p,"T"),"T"),
            t=>ClipKeyframeMath.EvaluateSorted(0,keys,t));
        Console.WriteLine("PASS advanced animation FFmpeg blend pixels (123 frames)");
    }

    internal static void Contracts()
    {
        var property = ClipKeyframeProperty.PositionX;
        var clip = new TimelineClip { Duration = 4 };
        var a = new ClipKeyframe(property, 0, -200, KeyframeEasing.Bezier)
            { BezierOut = .35, BezierIn = -.2 };
        var d = new ClipKeyframe(property, 4, 300);
        clip.Keyframes.AddRange(new[] { a, d });
        var (b, c) = ClipKeyframeMath.BezierControls(a, d);
        Require(Math.Abs(clip.EffectValue(property, 2) - (a.Value + 3 * b + 3 * c + d.Value) / 8) < 1e-9,
            "incorrect cubic midpoint");
        Require(clip.EffectValue(property, 0) == a.Value && clip.EffectValue(property, 4) == d.Value,
            "endpoints must be exact");
        var cropped = ClipKeyframeMath.CropAndRebase(clip.GetEffects(), clip.Keyframes, property, .25, 3.75, 60);
        Require(cropped.Count == 2 && cropped[0].Easing == KeyframeEasing.Bezier, "crop must retain an editable cubic");
        for (var i = 0; i <= 210; i++)
        {
            var t = i / 60d;
            Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, cropped, t) -
                clip.EffectValue(property, .25 + t)) < 1e-7, "cropped curve changed value");
        }
        for (var i = 1; i < 100; i++)
        {
            var t = 4 * i / 100d;
            var derivative = (clip.EffectValue(property, t + 1e-5) -
                clip.EffectValue(property, t - 1e-5)) / 2e-5;
            Require(Math.Abs(derivative - ClipKeyframeMath.VelocitySorted(clip.Keyframes, t)) < 1e-5,
                "velocity derivative differs from value curve");
        }
        var before = TimelineClipState.Capture(clip);
        clip.SetKeyframe(property, 0, -100);
        Require(clip.Keyframes[0].BezierOut == a.BezierOut && clip.Keyframes[0].BezierIn == a.BezierIn,
            "editing key value lost controls");
        Require(before.Restore().Keyframes.SequenceEqual(new[] { a, d }), "undo snapshot lost controls");
        var old = JsonSerializer.Deserialize<ClipKeyframe>("{\"Property\":2,\"Time\":0,\"Value\":0}");
        Require(old is not null && old.Easing == KeyframeEasing.Linear && old.BezierOut == 0 && old.BezierIn == 0,
            "legacy defaults changed");
        var copied = InspectorCurveClipboard.Copy(before.Restore(), property)!;
        var target = new TimelineClip { Duration = 5 };
        Require(copied.Paste(target, ClipKeyframeProperty.PositionY, .5, 60) &&
            target.Keyframes[0].BezierOut == a.BezierOut, "curve paste lost controls");
        var changed = InspectorKeyframeWorkflow.SetEasing(target, target.Keyframes.ToArray(), KeyframeEasing.Hold);
        Require(changed.Count == 2 && target.Keyframes.All(k => k.Easing == KeyframeEasing.Hold),
            "batch interpolation failed");
        var preset = AnimationPresets.Create(target, 4, 60);
        Require(preset.Count == 0, "preset overwrote existing animation");
        Require(AnimationPresets.Create(new TimelineClip { Duration = 4 }, 4, 60).Count == 4,
            "diagonal preset did not build two synchronized lanes");
        var dense = Enumerable.Range(0, 7).Select(i => new ClipKeyframe(property, i / 60d, i,
            KeyframeEasing.Bezier)).ToArray();
        Require(ClipKeyframeMath.CropAndRebase(clip.GetEffects(), dense, property, 0, .1, 60).Count == 7,
            "60fps keys merged during trim");
        var expression = ClipEffectFilterBuilder.Curve(clip.GetEffects(), new[] { a, d }, property);
        var changedExpression = ClipEffectFilterBuilder.Curve(clip.GetEffects(),
            new[] { a with { BezierOut = -.2 }, d }, property);
        Require(expression != changedExpression, "software curve/cache identity ignored handles");
        Require(TimelineClipState.Capture(clip).KeyframesJson != before.KeyframesJson,
            "snapshot cache ignored key changes");
        var model = new EditorProject();
        var layer = new TimelineClip { Name="Animation test adjustment", Duration = 4, IsAdjustmentLayer = true,
            TrackIndex=Enumerable.Range(0,model.Tracks.Count).First(model.IsVideoTrack) };
        var strength = new ClipKeyframe(ClipKeyframeProperty.AdjustmentStrength, 0, .2, KeyframeEasing.Bezier)
            { BezierOut = .4, BezierIn = -.1,BezierTimeOut=.13,BezierTimeIn=.91 };
        layer.Keyframes.AddRange(new[] { strength, new ClipKeyframe(strength.Property, 4, .9) });
        model.Clips.Add(layer);
        var path = Path.Combine(Path.GetTempPath(), "keyframe-contract.crypticvideo");
        var document = ProjectFileService.Capture(model, path, false, 300, 300);
        var reopened = ProjectFileService.ToModel(document, path);
        Require(document.Version==29 && reopened.Clips.Single().Keyframes.SequenceEqual(layer.Keyframes),
            "project version/model conversion lost handles");
        var roundtripPath=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".crypticvideo");
        try
        {
            ProjectFileService.SaveAsync(ProjectFileService.Capture(model,roundtripPath,false,300,300),roundtripPath).GetAwaiter().GetResult();
            var loaded=ProjectFileService.ReadAsync(roundtripPath).GetAwaiter().GetResult();
            Require(ProjectFileService.ToModel(loaded,roundtripPath).Clips.Single().Keyframes.SequenceEqual(layer.Keyframes),
                "project repair/read removed custom controls");
        }
        finally {if(File.Exists(roundtripPath))File.Delete(roundtripPath);}
        // Nonlinear temporal handles use inversion on both sides of the crop.
        var temporal=a with {BezierTimeOut=.08,BezierTimeIn=.92};
        Require(JsonSerializer.Deserialize<ClipKeyframe>(JsonSerializer.Serialize(temporal))==temporal,
            "temporal controls lost in JSON roundtrip");
        var original=new[]{temporal,d};
        var trimmed=ClipKeyframeMath.CropAndRebase(clip.GetEffects(),original,property,.37,3.53,60);
        for(var i=0;i<=1000;i++)
        {
            var t=3.16*i/1000;
            Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0,original,t+.37)-
                ClipKeyframeMath.EvaluateSorted(0,trimmed,t))<1e-7,"parametric trim altered curve");
        }
        Require(ClipEffectFilterBuilder.Curve(clip.GetEffects(),original,property).Contains("root("),"temporal software solver absent");
        Require(!ClipKeyframeMath.ValidTimeControls(.8,.2),"unordered handles accepted");
        var custom=UserAnimationPresets.Capture(before.Restore(),"Motion test");
        var fitted=UserAnimationPresets.Fit(custom,new TimelineClip {Duration=8},60);
        Require(fitted.Count==2 && fitted.Max(k=>k.Time)==8 && fitted[0].BezierOut==a.BezierOut,
            "user preset scaling lost curve");
        var effect=StackEffectRules.Create(StackEffectKind.Blur) with
        {
            AmountKeys=new[]{new StackAmountKeyframe(0,1,KeyframeEasing.Bezier){CurveOut=.1,CurveIn=.6},
                new StackAmountKeyframe(4,5)}
        };
        Require(StackEffectRules.IsValid(effect,false),"custom effect curve rejected");
        Require(JsonSerializer.Deserialize<StackEffect>(JsonSerializer.Serialize(effect))!.AmountKeys!.SequenceEqual(effect.AmountKeys!),
            "stack curve lost in JSON roundtrip");
        var crop=StackEffectAutomation.Rebase(effect,.5,3);
        for(var i=0;i<=120;i++)
        {
            var t=i/40d;
            Require(Math.Abs(StackEffectAutomation.Evaluate(effect,t+.5)-StackEffectAutomation.Evaluate(crop,t))<1e-8,
                "custom stack crop altered curve");
        }
        Require(StackEffectAutomation.Curve(effect)!=StackEffectAutomation.Curve(StackEffectAutomation.SetCurve(effect,0,0,KeyframeEasing.Bezier,.3,.8)),
            "stack curve controls ignored by software expression");
        var links=new EditorProject();
        var v=new TimelineClip{Duration=5,Start=1,LinkGroupId="linked"};
        var au=new TimelineClip{Duration=4,Start=2,LinkGroupId="linked",IsAudio=true,TrackIndex=1};
        links.Clips.Add(v);links.Clips.Add(au);
        v.SetKeyframe(ClipKeyframeProperty.VolumeDb,2,-10,KeyframeEasing.Bezier);
        Require(LinkedAnimationEditing.TryMirror(links,v,Array.Empty<ClipKeyframe>()) &&
            au.Keyframes.Single().Time==1,"linked edit was not sequence-time aligned");
        var previous=v.Keyframes.ToArray();
        v.SetKeyframe(ClipKeyframeProperty.VolumeDb,0,-5);
        Require(!LinkedAnimationEditing.TryMirror(links,v,previous) && au.Keyframes.Count==1,
            "out-of-bounds companion partially mutated");
        // Tail beyond the last key stays constant even if the final key
        // has dormant outgoing custom controls.
        var dormant=d with {Easing=KeyframeEasing.Bezier,BezierOut=.2,BezierIn=-.1};
        var tail=ClipKeyframeMath.CropAndRebase(clip.GetEffects(),new[]{a,dormant},property,2,6,60);
        Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0,tail,3)-d.Value)<1e-9,
            "crop animated beyond final key");
        // Insertion and crop are exact even for legacy easing modes.
        foreach(var mode in new[]{KeyframeEasing.Bezier,KeyframeEasing.EaseIn,
            KeyframeEasing.EaseOut,KeyframeEasing.EaseInOut,KeyframeEasing.Hold})
        {
            var left=temporal with {Easing=mode};
            var fixture=new TimelineClip{Duration=4};
            fixture.Keyframes.AddRange(new[]{left,d});
            Require(ClipKeyframeMath.InsertEvaluated(fixture,property,1.2345),"insert failed");
            for(var i=0;i<=400;i++)
            {
                var t=i/100d;
                Require(Math.Abs(fixture.EffectValue(property,t)-ClipKeyframeMath.EvaluateSorted(0,new[]{left,d},t))<1e-7,
                    "evaluated insertion altered authored curve");
            }
        }
        var near=ClipKeyframeMath.CropAndRebase(clip.GetEffects(),new[]{temporal,d},property,3.998,4,60);
        Require(near.Count==2&&Math.Abs(near[0].Time)<1e-9&&Math.Abs(near[1].Time-.002)<1e-8,
            "subframe trim collapsed its boundary");
        var insertedFx=StackEffectAutomation.InsertEvaluated(effect,0,1.2345,60);
        for(var i=0;i<=400;i++)
            Require(Math.Abs(StackEffectAutomation.Evaluate(effect,i/100d)-StackEffectAutomation.Evaluate(insertedFx,i/100d))<1e-8,
                "effect insertion altered curve");
        var pasteTarget=new TimelineClip{Duration=6};
        Require(copied.Paste(pasteTarget,property,.001,60)&&Math.Abs(pasteTarget.Keyframes[0].Time-.001)<1e-9,
            "absolute paste anchor rounded independently");
        Require(LinkedAnimationEditing.SetVolume(links,v,2,-12) &&
            au.Keyframes.Single().Value==-12,"explicit linked slider update rejected matching companion key");
        var adjustmentExpression=ClipEffectFilterBuilder.CachePerFrame(
            ClipEffectFilterBuilder.Curve(clip.GetEffects(),original,property,"T"),"T");
        Require(adjustmentExpression.Contains("ld(9)")&&adjustmentExpression.Contains("root("),"per-frame cache absent");
        var overshoot=new ClipKeyframe(property,0,0,KeyframeEasing.Bezier)
            {BezierOut=.45,BezierIn=.45,BezierTimeOut=.13,BezierTimeIn=.8};
        var flatEnd=new ClipKeyframe(property,4,0);
        var peak=ClipKeyframeMath.BezierExtrema(overshoot,flatEnd).Single();
        Require(peak>0&&peak<1&&ClipKeyframeMath.Segment(overshoot,flatEnd,peak)>600,
            "native qualification extrema missing");
        // P1 follow-up: identity is a slot, not a +/- tolerance.
        var micro=new TimelineClip{Duration=2};
        var microA=new ClipKeyframe(ClipKeyframeProperty.VolumeDb,1.0000002,-10);
        var microB=new ClipKeyframe(ClipKeyframeProperty.VolumeDb,1.0000008,-20);
        micro.Keyframes.AddRange(new[]{microA,microB});
        Require(micro.RemoveKeyframe(microA.Property,microA.Time)&&micro.Keyframes.SequenceEqual(new[]{microB}),
            "adjacent slot removed with selected key");
        var linkedProject=new EditorProject();
        var source=new TimelineClip{Start=0,Duration=4,LinkGroupId="trimmed"};
        var companion=new TimelineClip{Start=1,Duration=3,LinkGroupId="trimmed",IsAudio=true,TrackIndex=1};
        linkedProject.Clips.Add(source);linkedProject.Clips.Add(companion);
        var leftVolume=new ClipKeyframe(microA.Property,0,-20,KeyframeEasing.Bezier)
            {BezierOut=.15,BezierIn=-.1,BezierTimeOut=.1,BezierTimeIn=.8};
        var rightVolume=new ClipKeyframe(microA.Property,4,-8);
        source.Keyframes.AddRange(new[]{leftVolume,rightVolume});
        companion.Keyframes.AddRange(ClipKeyframeMath.CropAndRebase(source.GetEffects(),source.Keyframes,microA.Property,1,4));
        var s0=source.Keyframes.ToArray();var c0=companion.Keyframes.ToArray();
        Require(LinkedAnimationEditing.EditKey(linkedProject,source,microA.Property,2),
            "valid insertion rejected due to earlier key outside trimmed companion");
        for(var k=0;k<=300;k++)
        {
            var t=k/100d;
            Require(Math.Abs(source.EffectValue(microA.Property,t+1)-ClipKeyframeMath.EvaluateSorted(0,s0,t+1))<1e-8,
                "linked insertion changed primary shape");
            Require(Math.Abs(companion.EffectValue(microA.Property,t)-ClipKeyframeMath.EvaluateSorted(0,c0,t))<1e-8,
                "linked insertion changed companion shape");
        }
        var savedKeys=source.Keyframes.ToArray();
        Require(!LinkedAnimationEditing.EditKey(linkedProject,source,microA.Property,.5)&&source.Keyframes.SequenceEqual(savedKeys),
            "out-of-bounds linked insertion partially changed primary");
        var volumeA=new TimelineClip{Duration=2,LinkGroupId="micro"};
        var volumeB=new TimelineClip{Duration=2,LinkGroupId="micro",IsAudio=true,TrackIndex=1};
        linkedProject.Clips.Add(volumeA);linkedProject.Clips.Add(volumeB);
        volumeA.Keyframes.AddRange(new[]{microA,microB});volumeB.Keyframes.AddRange(new[]{microA,microB});
        volumeA.RemoveKeyframe(microA.Property,microA.Time);
        Require(LinkedAnimationEditing.TryMirror(linkedProject,volumeA,new[]{microA,microB})&&volumeB.Keyframes.SequenceEqual(new[]{microB}),
            "linked removal deleted adjacent slot");
        var sliderFixture=before.Restore();
        var sliderOriginal=sliderFixture.Keyframes.ToArray();
        var evaluated=sliderFixture.EffectValue(property,1.2345);
        ClipTransformEditing.Set(sliderFixture,property,1.2345,evaluated);
        for(var k=0;k<=400;k++)
            Require(Math.Abs(sliderFixture.EffectValue(property,k/100d)-
                ClipKeyframeMath.EvaluateSorted(0,sliderOriginal,k/100d))<1e-7,
                "ordinary transform edit altered evaluated curve");
        var template=MotionGraphicsTemplateLibrary.BuiltIns().First() with
        {
            PositionX=0,Duration=4,Keys=new[]{
                new ClipKeyframe(property,0,800,KeyframeEasing.Bezier){BezierOut=1,BezierIn=1},
                new ClipKeyframe(property,4,800)}
        };
        var scaled=MotionGraphicsTemplateLibrary.ScaleKeys(template,4,.5);
        Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0,scaled,2)-460)<1e-8,
            "motion strength scaled raw rather than effective handles");
        var denseTemplate=template with {Keys=new[]{new ClipKeyframe(property,0,0),
            new ClipKeyframe(property,.002,10),new ClipKeyframe(property,4,30)}};
        Require(MotionGraphicsTemplateLibrary.ScaleKeys(denseTemplate,.5,1).Length==3,
            "template scaling silently discarded a subframe key");
        var steep=new ClipKeyframe(property,0,0,KeyframeEasing.Bezier)
            {BezierOut=1d/1920,BezierTimeOut=.002,BezierTimeIn=.7};
        Require(Math.Abs(ClipKeyframeMath.EndpointVelocity(steep,new ClipKeyframe(property,1,1),false)!.Value-500)<1e-8,
            "endpoint velocity excluded from graph range");
        Require(ClipKeyframeMath.EndpointVelocity(steep with {BezierTimeOut=0},new ClipKeyframe(property,1,1),false) is null,
            "singular velocity treated as finite");
        var boundaries=Enumerable.Range(0,2048).Select(k=>k.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var leaves=Enumerable.Repeat("0",2049).ToArray();
        var tree=ClipEffectFilterBuilder.SegmentTree("T",boundaries,leaves);
        int depth=0,maxDepth=0;
        foreach(var ch in tree)
        {
            if(ch=='(')maxDepth=Math.Max(maxDepth,++depth);
            else if(ch==')')depth--;
        }
        Require(depth==0&&maxDepth<30,"dense curve expression exceeds bounded parser depth");
        var aliasSource=new TimelineClip{Duration=2,LinkGroupId="alias"};
        var aliasTarget=new TimelineClip{Start=.0000004,Duration=2,LinkGroupId="alias",IsAudio=true,TrackIndex=1};
        linkedProject.Clips.Add(aliasSource);linkedProject.Clips.Add(aliasTarget);
        aliasSource.Keyframes.AddRange(new[]{microA,microB});
        var aliased=microB with {Time=microB.Time-aliasTarget.Start};
        aliasTarget.Keyframes.Add(aliased);
        aliasSource.RemoveKeyframe(microA.Property,microA.Time);
        Require(!LinkedAnimationEditing.TryMirror(linkedProject,aliasSource,new[]{microA,microB}) &&
            aliasTarget.Keyframes.SequenceEqual(new[]{aliased}),"ambiguous offset deletion changed companion");
        var almostHold=new[]{new ClipKeyframe(property,0,-100,KeyframeEasing.Hold),
            new ClipKeyframe(property,1+5e-10,100),new ClipKeyframe(property,2,100)};
        Require(ClipKeyframeMath.EvaluateSorted(0,almostHold,1)==-100,"hold changed before exact key timestamp");
        var full=new TimelineClip{Duration=10,PositionY=15};
        full.Keyframes.AddRange(Enumerable.Range(0,2046).Select(k=>new ClipKeyframe(property,k/1000d,k%100)));
        full.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.PositionY,0,10));
        var fullBefore=full.Keyframes.ToArray();
        Require(!ClipTransformEditing.SetMany(full,5,(property,20),(ClipKeyframeProperty.PositionY,30)) &&
            full.Keyframes.SequenceEqual(fullBefore)&&full.PositionY==15,
            "multi-axis transform partially committed at key limit");
        Console.WriteLine("PASS advanced keyframe animation contracts");
    }
}
