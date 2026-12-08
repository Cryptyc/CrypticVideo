using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrypticVideo.Services;

/// <summary>Materializes deterministic graph markers as private loopback
/// Y4M coverage sources. No multi-gigabyte raw intermediate files, no
/// external network traffic and no extra FFmpeg decoder processes.
/// A graph can reconnect during negotiation; every connection starts at
/// the same frame. Each connection has bounded row storage and backpressure.
/// </summary>
internal sealed class SoftwareMaskStreams : IDisposable
{
    private const string Prefix="cv-mask-stream-";
    private static readonly Regex Markers=new(Prefix+"[A-Za-z0-9_-]+",
        RegexOptions.CultureInvariant|RegexOptions.Compiled);
    private static readonly SemaphoreSlim RasterSlots=new(Math.Max(1,Math.Min(4,Environment.ProcessorCount/2)));
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _token;
    private readonly List<TcpListener> _listeners=new();
    private readonly List<Task> _workers=new();
    private string? _script;
    private Process? _process;
    private Exception? _failure;
    private int _disposed;
    private SoftwareMaskStreams(CancellationToken token)
    {
        _stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        _token=_stop.Token;
    }

    internal static string Marker(MaskRasterRequest request)
    {
        request.Validate();
        using var buffer=new MemoryStream();
        using(var gzip=new BrotliStream(buffer,CompressionLevel.Fastest,true))
            JsonSerializer.Serialize(gzip,request);
        return Prefix+Convert.ToBase64String(buffer.ToArray()).TrimEnd('=')
            .Replace('+','-').Replace('/','_');
    }

    private static MaskRasterRequest Decode(string marker)
    {
        var b64=marker[Prefix.Length..].Replace('-','+').Replace('_','/');
        b64=b64.PadRight((b64.Length+3)/4*4,'=');
        using var buffer=new MemoryStream(Convert.FromBase64String(b64));
        using var gzip=new BrotliStream(buffer,CompressionMode.Decompress);
        var request=JsonSerializer.Deserialize<MaskRasterRequest>(gzip)
            ??throw new InvalidDataException("Missing software mask raster.");
        request.Validate();return request;
    }

    // Central process boundary covers timeline preview, both export paths,
    // native parity reference, prerender and the legacy direct decoder.
    internal static SoftwareMaskStreams? Prepare(ProcessStartInfo info,CancellationToken token,
        out int graphArgument,out string? original)
    {
        graphArgument=-1;original=null;
        for(var i=0;i+1<info.ArgumentList.Count;i++)
        {
            var arg=info.ArgumentList[i];
            if(arg is not ("-/filter_complex" or "-filter_complex_script" or "-filter_complex"))continue;
            var isFile=arg!="-filter_complex";
            var source=info.ArgumentList[i+1];
            var graph=isFile?File.ReadAllText(source):source;
            if(!graph.Contains(Prefix,StringComparison.Ordinal))continue;
            var batch=new SoftwareMaskStreams(token);
            try
            {
                // Use a distinct stream per occurrence, even when identical
                // masks appear in two nested timelines at the same time.
                var resolved=Markers.Replace(graph,m=>batch.Open(Decode(m.Value)));
                if(isFile)
                {
                    batch._script=Path.Combine(Path.GetTempPath(),
                        "cv-raster-graph-"+Guid.NewGuid().ToString("N")+".ffgraph");
                    File.WriteAllText(batch._script,resolved,new UTF8Encoding(false));
                }
                graphArgument=i+1;original=source;
                info.ArgumentList[graphArgument]=isFile?batch._script!:resolved;
                return batch;
            }
            catch{batch.Dispose();throw;}
        }
        return null;
    }

    private string Open(MaskRasterRequest request)
    {
        _token.ThrowIfCancellationRequested();
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start(8);_listeners.Add(listener);
        var port=((IPEndPoint)listener.LocalEndpoint).Port;
        _workers.Add(Task.Run(()=>AcceptAsync(listener,request)));
        // The movie filename is single-quoted by the graph builder;
        // option separators must still be escaped at filter-option level.
        return "tcp\\://127.0.0.1\\:"+port.ToString(CultureInfo.InvariantCulture);
    }

    internal void Attach(Process process)
    {
        if(process.HasExited){Dispose();return;}
        // Own a separate observer handle: streaming preview callers may
        // dispose their Process wrapper immediately after requesting Kill.
        Process observer;
        try{observer=Process.GetProcessById(process.Id);}
        catch(ArgumentException){Dispose();return;}
        if(Volatile.Read(ref _disposed)!=0){observer.Dispose();ChildProcess.Kill(process);return;}
        Volatile.Write(ref _process,observer);
        try
        {
            observer.Exited+=(_,_)=>Dispose();
            observer.EnableRaisingEvents=true;
            if(Volatile.Read(ref _failure) is not null)ChildProcess.Kill(observer);
            if(observer.HasExited)Dispose();
        }
        catch(InvalidOperationException) when(Volatile.Read(ref _disposed)!=0) {}
    }

    private async Task AcceptAsync(TcpListener listener,MaskRasterRequest request)
    {
        // Reinitialization/probing can create more than one reader.
        // Keep an upper bound on live readers per source.
        using var slots=new SemaphoreSlim(4);
        var pending=new List<Task>();
        try
        {
            while(!_token.IsCancellationRequested)
            {
                await slots.WaitAsync(_token).ConfigureAwait(false);
                TcpClient client;
                try{client=await listener.AcceptTcpClientAsync(_token).ConfigureAwait(false);}
                catch{slots.Release();throw;}
                pending.RemoveAll(t=>t.IsCompleted);
                pending.Add(Task.Run(async ()=>{
                    try{await ServeAsync(client,request).ConfigureAwait(false);}
                    finally{slots.Release();}
                }));
            }
        }
        catch(Exception ex) when(_token.IsCancellationRequested ||
            ex is OperationCanceledException or ObjectDisposedException) {}
        catch(Exception ex){Fail(ex);}
        finally
        {
            try{await Task.WhenAll(pending).ConfigureAwait(false);}
            catch(Exception ex){if(!_token.IsCancellationRequested)Fail(ex);}
        }
    }

    private async Task ServeAsync(TcpClient client,MaskRasterRequest request)
    {
        using(client)
        using(_token.Register(()=>client.Dispose()))
        {
            try
            {
                client.NoDelay=true;
                var stream=client.GetStream();
                var t=request.Timing;
                var header=FormattableString.Invariant(
                    $"YUV4MPEG2 W{t.Width} H{t.Height} F{t.Rate.Numerator}:{t.Rate.Denominator} Ip A1:1 C{(request.BitDepth==10?"mono10":"mono")} XCOLORRANGE=FULL\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header),_token).ConfigureAwait(false);
                var raster=new SoftwareMaskRasterizer(request);
                var rowBytes=checked(t.Width*(request.BitDepth==10?2:1));
                const int rowsPerChunk=8;
                var chunk=new byte[rowBytes*rowsPerChunk];
                var frameHeader=Encoding.ASCII.GetBytes("FRAME\n");
                var frames=request.Frames;
                for(long frame=0;frame<frames;frame++)
                {
                    _token.ThrowIfCancellationRequested();
                    await stream.WriteAsync(frameHeader,_token).ConfigureAwait(false);
                    await RasterSlots.WaitAsync(_token).ConfigureAwait(false);
                    try{raster.BeginFrame(frame);}
                    finally{RasterSlots.Release();}
                    for(var y=0;y<t.Height;y+=rowsPerChunk)
                    {
                        var rows=Math.Min(rowsPerChunk,t.Height-y);
                        await RasterSlots.WaitAsync(_token).ConfigureAwait(false);
                        try
                        {
                            for(var r=0;r<rows;r++)
                                raster.Row(y+r,chunk.AsSpan(r*rowBytes,rowBytes));
                        }
                        finally{RasterSlots.Release();}
                        // Never hold a raster slot across socket writes:
                        // FFmpeg may need to pull from another mask first.
                        await stream.WriteAsync(chunk.AsMemory(0,rows*rowBytes),_token).ConfigureAwait(false);
                    }
                }
            }
            // A probe, seek, graph reinit or early output-frame limit may
            // close its socket before EOF. That is normal consumer behavior.
            catch(Exception ex) when(_token.IsCancellationRequested ||
                ex is IOException or SocketException or ObjectDisposedException) {}
            catch(Exception ex){Fail(ex);}
        }
    }

    private void Fail(Exception ex)
    {
        if(Interlocked.CompareExchange(ref _failure,ex,null) is not null)return;
        DiagnosticsLog.LogIgnored("Software mask raster failed",ex);
        ChildProcess.Kill(Volatile.Read(ref _process));
        Dispose();
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;
        _stop.Cancel();
        foreach(var listener in _listeners)listener.Stop();
        if(_script is not null)
            try{File.Delete(_script);}catch(IOException){}catch(UnauthorizedAccessException){}
        Interlocked.Exchange(ref _process,null)?.Dispose();
        // Do not dispose the linked source until all registrations unwind.
        _=Task.WhenAll(_workers.ToArray()).ContinueWith(_=>_stop.Dispose(),
            CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }
}
