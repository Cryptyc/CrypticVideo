using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    /// <summary>Frame-accurate, typed trim/move operations. The advanced
    /// modes use AdvancedTimelineEdit, exactly like drag edits, and enter
    /// the editor's normal BeginEdit/CommitEdit undo history.</summary>
    private async void TimelinePrecisionEdit_Click()
    {
        var clip = SelectedClip();
        if (clip is null)
        {
            SetStatus("Select a clip to use Precision Editing."); return;
        }
        var project=_project;
        var clipId=clip.Id;
        var dialog=new Window
        {
            Title="Precision Timeline Editing — CrypticVideo",
            Width=550,Height=435,MinWidth=455,MinHeight=390,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=Brush.Parse("#171B24")
        };
        var root=new StackPanel{Margin=new Thickness(18),Spacing=11};
        root.Children.Add(new TextBlock
        {
            Text="FRAME-ACCURATE CLIP EDITING",FontSize=17,
            FontWeight=FontWeight.Bold,Foreground=Brush.Parse("#EBF3FF")
        });
        var details=new TextBlock
        {
            Text=$"{clip.Name} • {_project.Tracks[clip.TrackIndex].Name}\n" +
                $"Timeline start {clip.Start:0.000}s • " +
                $"Duration {clip.Duration:0.000}s • Source In {clip.SourceIn:0.000}s",
            TextWrapping=TextWrapping.Wrap,Foreground=Brush.Parse("#C5D7EF")
        };
        root.Children.Add(details);
        var mode=new ComboBox
        {
            ItemsSource=new[]
            {
                "Set timeline start (absolute frame)",
                "Move to track (track selector)",
                "Ripple trim in (signed frames)",
                "Ripple trim out (signed frames)",
                "Roll edit in (signed frames)",
                "Roll edit out (signed frames)",
                "Slip source in clip (signed frames)",
                "Slide between neighbours (signed frames)"
            },
            SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch
        };
        root.Children.Add(mode);
        var valueLabel=new TextBlock
        {
            Text="Absolute timeline frame (from 0)",
            Foreground=Brush.Parse("#BDD0EB")
        };
        var value=new TextBox
        {
            Text=((int)Math.Round(clip.Start*_project.FrameRate)).ToString(
                CultureInfo.InvariantCulture),
            Watermark="Frame count (integer)"
        };
        root.Children.Add(valueLabel);
        root.Children.Add(value);
        var trackPicker=new ComboBox
        {
            ItemsSource=_project.Tracks.Select((t,i)=>
                $"{i}: {t.Name} ({t.Kind})" +
                (_project.LockedTracks[i]?" • LOCKED":"")).ToArray(),
            SelectedIndex=clip.TrackIndex
        };
        root.Children.Add(trackPicker);
        var help=new TextBlock
        {
            Text="Edits use exact project frames. Linked audio/video stays aligned; " +
                "locked tracks, missing neighbours and insufficient source handles " +
                "block operations. Signed offsets: negative moves earlier, " +
                "positive moves later.",
            Foreground=Brush.Parse("#A9BCD7"),TextWrapping=TextWrapping.Wrap
        };
        root.Children.Add(help);
        var status=new TextBlock
        {
            Text="Ready. Select the operation and apply.",
            Foreground=Brush.Parse("#B6E1FF"),TextWrapping=TextWrapping.Wrap
        };
        root.Children.Add(status);
        var controls=new StackPanel
        {
            Orientation=Orientation.Horizontal,
            HorizontalAlignment=HorizontalAlignment.Right,Spacing=8
        };
        var apply=new Button{Content="Apply precision edit"};
        var cancel=new Button{Content="Cancel"};
        controls.Children.Add(cancel);controls.Children.Add(apply);
        root.Children.Add(controls);
        void ModeChanged()
        {
            var index=mode.SelectedIndex;
            trackPicker.IsVisible=index==1;
            value.IsVisible=index!=1;
            valueLabel.IsVisible=index!=1;
            valueLabel.Text=index==0?"Absolute timeline frame (from 0)":
                "Signed frame offset (positive / negative)";
            value.Text=index==0
                ?((int)Math.Round(clip.Start*_project.FrameRate))
                    .ToString(CultureInfo.InvariantCulture):"0";
        }
        mode.SelectionChanged+=(_,_)=>ModeChanged();
        ModeChanged();
        cancel.Click+=(_,_)=>dialog.Close();
        apply.Click+=(_,_)=>
        {
            try
            {
                var active=project.Clips.FirstOrDefault(c=>c.Id==clipId);
                if(!ReferenceEquals(_project,project) || active is null ||
                   project.ActiveSequenceId!=_precisionSequence)
                {
                    status.Text="Source sequence changed. Reopen Precision Editing.";
                    return;
                }
                var index=mode.SelectedIndex;
                if(index<0)return;
                var frames=0;
                if(index!=1 &&
                   (!int.TryParse(value.Text,NumberStyles.Integer,
                       CultureInfo.InvariantCulture,out frames) ||
                    Math.Abs((long)frames)>project.FrameRate*24L*3600))
                {
                    status.Text="Enter a valid integer frame count within 24 hours.";
                    return;
                }
                var success=false;
                var actualFrames=0;
                ExecuteTimelineCommand(()=>
                {
                    if(index==0)
                        return success=TimelinePrecisionEditing.SetStartFrame(
                            project,active,frames);
                    if(index==1)
                        return success=TimelinePrecisionEditing.MoveToTrack(
                            project,active,trackPicker.SelectedIndex);
                    var tool=index switch
                    {
                        2 or 3 => TimelineTool.Ripple,
                        4 or 5 => TimelineTool.Roll,
                        6 => TimelineTool.Slip,
                        _ => TimelineTool.Slide
                    };
                    var leftEdge=index is 2 or 4;
                    return success=TimelinePrecisionEditing.ApplyAdvancedFrames(
                        project,active,tool,leftEdge,frames,out actualFrames);
                }, "Precision edit applied.", "Edit blocked by source handles, locked tracks, missing adjacent clips or unchanged frame value.");
                if(success)
                {
                    SetStatus(index<=1?"Precision edit applied.":
                        $"Precision {mode.SelectedItem}: {actualFrames:+#;-#;0} frame(s).");
                    dialog.Close();
                }
                else status.Text="The requested edit could not be applied. " +
                    "Check track locks, neighbour alignment and source handles.";
            }
            catch(Exception ex)
            {
                DiagnosticsLog.Write("Precision timeline edit failed",ex);
                status.Text="Precision edit failed: "+ex.Message;
            }
        };
        dialog.Content=root;
        var sequenceId=project.ActiveSequenceId;
        _precisionSequence=sequenceId;
        await dialog.ShowDialog(this);
    }

    private string? _precisionSequence;
}
