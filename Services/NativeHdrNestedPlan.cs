using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Only neutral, full-duration, matching-canvas nested wrappers are identity
/// video operations. Never flatten sibling layers into a nested scene.
/// The caller retains the original sequence for audio and export parity.
/// </summary>
internal static class NativeHdrNestedPlan
{
    internal static RenderSequence Flatten(RenderSequence sequence)
    {
        for(int depth=0;depth<8;depth++)
        {
            if(!sequence.Clips.Any(c=>!c.IsAudio && c.NestedSequence is not null))return sequence;
            var video=sequence.Clips.Where(c=>!c.IsAudio).ToArray();
            if(video.Length!=1 || video[0].NestedSequence is not { } child)
                throw new NotSupportedException("Nested HDR compositing requires an isolated native subgraph.");
            var clip=video[0];
            if(sequence.TransparentComposition || child.TransparentComposition ||
                sequence.VideoPrerollFrames!=0 || child.VideoPrerollFrames!=0 ||
                !Equals(sequence.Settings,child.Settings) || !Equals(sequence.ColourSettings,child.ColourSettings) ||
                Math.Abs(clip.Start)>1e-8 || Math.Abs(clip.SourceIn)>1e-8 ||
                Math.Abs(clip.Duration-sequence.DurationSeconds)>1e-8 ||
                Math.Abs(clip.Duration-child.DurationSeconds)>1e-8 ||
                clip.IsAdjustmentLayer || clip.IsStillImage || clip.Effects.HasVideoTransform ||
                clip.Keyframes.Count!=0 || clip.VideoTransition!=VideoTransitionKind.None ||
                clip.VideoFadeIn!=0 || clip.VideoFadeOut!=0 || clip.TimeRemap.Enabled ||
                clip.BlendMode!=ClipBlendMode.Normal || clip.SourceCorrection is not null ||
                clip.SourceEffects?.Count>0 || clip.SoftwareEffectStack is not null ||
                Math.Abs(clip.SoftwareEffectTimeOffset)>1e-8 || clip.PreviewIntermediate is not null ||
                clip.PreviewVideoPath is not null || clip.CaptionText is not null ||
                (sequence.Tracks is { } tracks && (clip.TrackIndex<0 || clip.TrackIndex>=tracks.Count ||
                    !tracks[clip.TrackIndex].Visible || Math.Abs(tracks[clip.TrackIndex].Opacity-1)>1e-8)))
                throw new NotSupportedException("Native HDR nested wrapper is not an identity video operation.");
            sequence=child;
        }
        throw new NotSupportedException("Native HDR nested wrapper depth limit exceeded.");
    }
}
