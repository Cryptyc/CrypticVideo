using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo;

internal sealed partial class DeliveryWindow
{
    private async Task RunJobQcAsync(DeliveryJob job,CancellationToken token)
    {
        job.State="Checking";
        job.Detail="Checking exported media…";
        RefreshQueue();
        try
        {
            var progress=new Progress<string>(detail=>
            {
                if (job.State is not ("Checking" or "Canceling")) return;
                job.Detail=detail;
                RefreshQueue();
            });
            var report=await ExportQualityControlService.AnalyseAsync(
                job.Settings.Destination, new ExportQcOptions(),
                job.Sequence.DurationSeconds,job.Settings.Width,job.Settings.Height,
                job.Sequence.FramesPerSecond,
                TimelineRenderService.HasAudio(job.Sequence),
                job.Settings.Format==ProfessionalExportFormat.PngSequence,
                progress,token);
            token.ThrowIfCancellationRequested();
            job.QcReport=report;
            try
            {
                job.QcReportPath=await ExportQualityControlService.SaveReportAsync(
                    report,token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                job.QcReportPath="";
                DiagnosticsLog.Write("QC report save failed",ex);
            }
            job.Detail="QC "+report.Summary+
                (report.Issues.Count>0?" • "+report.Issues[0].Message:"");
        }
        catch(OperationCanceledException)
        {
            // Output was already committed. Canceling QC cannot roll back
            // a successfully rendered export or mark the file as missing.
            job.Detail="QC canceled; rendered output retained. Run QC selected export to retry.";
        }
        catch(Exception ex)
        {
            DiagnosticsLog.Write("Delivery QC failed",ex);
            job.Detail="QC could not complete: "+ex.Message+
                " • rendered output retained; retry QC separately.";
        }
        finally
        {
            job.State="Completed";
            RefreshQueue();
        }
    }

    private async Task RecheckSelectedAsync()
    {
        var job=Selected();
        if(job is null || job.State!="Completed" || _workerRunning)return;
        _workerRunning=true;
        job.Cancellation=new CancellationTokenSource();
        try
        {
            job.QcReport=null;
            job.QcReportPath="";
            await RunJobQcAsync(job,job.Cancellation.Token);
        }
        finally
        {
            job.Cancellation.Dispose();
            job.Cancellation=null;
            _workerRunning=false;
            RefreshQueue();
            StartQueue();
        }
    }

    private void ShowSelectedQcReport()
    {
        var job=Selected();
        if(job?.QcReport is not { } report)return;
        var text=ReportText(report);
        var dialog=new Window
        {
            Title="Export Quality Control — "+Path.GetFileName(report.File),
            Width=830,Height=620,MinWidth=560,MinHeight=380,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=Brush.Parse("#171B24")
        };
        var stack=new StackPanel { Margin=new Thickness(16),Spacing=10 };
        stack.Children.Add(new TextBlock
        {
            Text="DELIVERY QUALITY REPORT — "+report.Summary,
            FontSize=17,FontWeight=FontWeight.Bold,
            Foreground=Brush.Parse("#E4EEFF")
        });
        stack.Children.Add(new TextBlock
        {
            Text="Warnings flag potential problems, not automatic failures. " +
                "Review intentional black/slate sections and creative silence. " +
                "A/V timestamps cannot establish perceptual lip sync.",
            TextWrapping=TextWrapping.Wrap,
            Foreground=Brush.Parse("#B4C5DF")
        });
        stack.Children.Add(new TextBox
        {
            Text=text,IsReadOnly=true,AcceptsReturn=true,
            TextWrapping=TextWrapping.Wrap,MinHeight=390
        });
        stack.Children.Add(new TextBlock
        {
            Text=job.QcReportPath.Length>0
                ?"Saved report: "+job.QcReportPath
                :"Report is currently displayed in memory.",
            TextWrapping=TextWrapping.Wrap,Foreground=Brush.Parse("#AFC0D8")
        });
        dialog.Content=new ScrollViewer { Content=stack };
        dialog.Show(this);
    }

    internal static string ReportText(ExportQcReport report)
    {
        var lines=new List<string>
        {
            report.Summary, "File: "+report.File,
            $"Size: {report.FileBytes:N0} bytes",
            $"Duration: {report.DurationSeconds:0.###}s " +
                $"(expected {report.ExpectedDurationSeconds:0.###}s)",
            "Full decode completed: "+report.DecodedSuccessfully,
            report.Sha256.Length==0?"SHA-256: not recorded":
                "SHA-256: "+report.Sha256,"",
            "Findings:"
        };
        foreach(var i in report.Issues)
            lines.Add($"[{i.Severity}] {i.Category} " +
                (i.StartSeconds is null?"":$"{i.StartSeconds:0.###}–{i.EndSeconds:0.###}s ") +
                "— "+i.Message);
        if(report.Issues.Count==0)lines.Add("No issues detected within the selected QC thresholds.");
        return string.Join(Environment.NewLine,lines);
    }
}
