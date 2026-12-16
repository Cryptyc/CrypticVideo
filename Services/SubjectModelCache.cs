using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;

namespace CrypticVideo.Services;

/// <summary>One exclusively leased inference session. Native inference allocations
/// are estimated rather than hard-capped by the CLR.</summary>
internal static class SubjectModelCache
{
    internal const long MaxModelBytes=256L*1024*1024;
    internal const long MaxSessionEstimate=1536L*1024*1024;
    private const long Headroom=512L*1024*1024;
    private static readonly object Gate=new();
    private static InferenceSession? _session;
    private static SubjectModelSettings? _identity;
    private static bool _usingDirectML;
    private static bool _directMLFailed;
    private static long _lastUse,_baseline,_hits,_loads,_evictions;
    private static readonly Timer IdleTimer=new(_=>TrimIdle(),null,
        TimeSpan.FromSeconds(15),TimeSpan.FromSeconds(15));
    internal readonly record struct Statistics(long Hits,long Loads,long Evictions,bool Resident);
    internal static Statistics Stats { get { lock(Gate)return new(_hits,_loads,_evictions,_session is not null); } }

    internal static async Task<SubjectModelSettings> ValidateAsync(string path,CancellationToken token)
    {
        using var lease=await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal,2,1,token,"Validate local subject model");
        return await Task.Run(()=>WithGate(lease.Token,()=>{
            using var file=OpenModel(path);
            var identity=new SubjectModelSettings(Path.GetFullPath(path),Hash(file,lease.Token));
            EnsureSession(file,identity,lease.Token,false);
            return identity;
        }),lease.Token);
    }

    internal static T Use<T>(SubjectModelSettings identity,CancellationToken token,
        Func<InferenceSession,CancellationToken,T> run,bool allowGpu=false) => WithGate(token,()=>{
        using var file=OpenModel(identity.Path);
        if(!Hash(file,token).Equals(identity.Sha256,StringComparison.OrdinalIgnoreCase))
        {
            Evict();
            throw new InvalidOperationException("The configured ONNX model changed. Select and validate it again.");
        }
        using var gpu=allowGpu && OperatingSystem.IsWindows() && !_directMLFailed &&
            Environment.GetEnvironmentVariable("CRYPTICVIDEO_SUBJECT_CPU")!="1" && DirectMLBuild
            ?GpuWorkloadAdmission.Shared.TryAcquireTracking():null;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,gpu?.Preemption??CancellationToken.None);
        var session=EnsureSession(file,identity,token,gpu is not null && !linked.IsCancellationRequested);
        if(!_usingDirectML)gpu?.Dispose();
        try
        {
            token.ThrowIfCancellationRequested();
            T result;
            try
            {
                var runToken=_usingDirectML?linked.Token:token;
                result=run(session,runToken);
                runToken.ThrowIfCancellationRequested();
            }
            catch(Exception ex) when(!allowGpu && _usingDirectML && !token.IsCancellationRequested &&
                (ex is OnnxRuntimeException || ex is OperationCanceledException && linked.IsCancellationRequested))
            {
                // Restart the entire pure inference batch: never mix partial GPU and CPU results.
                DiagnosticsLog.LogIgnored("Subject DirectML runtime failure; retrying on CPU",ex);
                if(!linked.IsCancellationRequested)_directMLFailed=true;
                Evict();
                gpu?.Dispose();
                token.ThrowIfCancellationRequested();
                file.Position=0;
                session=EnsureSession(file,identity,token,false);
                result=run(session,token);
            }
            token.ThrowIfCancellationRequested();
            CheckResidentBudget();
            return result;
        }
        catch { Evict();throw; }
        finally
        {
            _lastUse=Stopwatch.GetTimestamp();
            if(_usingDirectML || UnderPressure())Evict();
        }
    });

    internal static bool DirectMLBuild =>
#if SUBJECT_DIRECTML
        true;
#else
        false;
#endif
    internal static void VerifyIdentity(SubjectModelSettings identity,CancellationToken token)
    {
        using var file=OpenModel(identity.Path);
        if(!Hash(file,token).Equals(identity.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The configured ONNX model changed. Select and validate it again.");
    }

    private static T WithGate<T>(CancellationToken token,Func<T> work)
    {
        while(!Monitor.TryEnter(Gate,100))token.ThrowIfCancellationRequested();
        try {token.ThrowIfCancellationRequested();return work();}
        finally {Monitor.Exit(Gate);}
    }

    private static FileStream OpenModel(string path)
    {
        if(!Path.IsPathFullyQualified(path) ||
            !Path.GetExtension(path).Equals(".onnx",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a trusted local .onnx model.");
        var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>0 && file.Length<=MaxModelBytes)return file;
        file.Dispose();
        throw new InvalidOperationException("Choose a self-contained ONNX model no larger than 256 MiB.");
    }

    private static string Hash(Stream file,CancellationToken token)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[128*1024];
        int count;
        while((count=file.Read(buffer,0,buffer.Length))>0)
        {token.ThrowIfCancellationRequested();hash.AppendData(buffer,0,count);}
        file.Position=0;
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool UnderPressure()
    {
        var info=GC.GetGCMemoryInfo();
        return (info.HighMemoryLoadThresholdBytes>0 &&
            info.MemoryLoadBytes>=info.HighMemoryLoadThresholdBytes*.90) ||
            AdaptivePreviewPolicy.HighMemoryPressure();
    }

    internal static long Estimate(long modelBytes) => checked(modelBytes*4+Headroom);
    private static void Admit(long modelBytes)
    {
        var info=GC.GetGCMemoryInfo();
        var estimate=Estimate(modelBytes);
        if(UnderPressure() || estimate>MaxSessionEstimate ||
            (info.TotalAvailableMemoryBytes>0 &&
             estimate+Headroom>info.TotalAvailableMemoryBytes-Math.Max(0,info.MemoryLoadBytes)))
            throw new InvalidOperationException("Insufficient memory headroom for local subject inference. Close other workloads or select a smaller model.");
    }

    private static long PrivateBytes()
    {
        using var process=Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    private static void CheckResidentBudget()
    {
        if(PrivateBytes()-_baseline>MaxSessionEstimate)
        {
            Evict();
            throw new InvalidOperationException("Subject model exceeded the estimated resident memory budget. Use a smaller model.");
        }
    }

    private static InferenceSession EnsureSession(FileStream file,SubjectModelSettings identity,CancellationToken token,bool allowGpu)
    {
        if(UnderPressure())
        {
            Evict();
            throw new InvalidOperationException("Subject inference is unavailable under current memory pressure.");
        }
        if(_session is not null && _identity==identity && (!allowGpu || _usingDirectML))
        {
            CheckResidentBudget();_hits++;_lastUse=Stopwatch.GetTimestamp();return _session!;
        }
        Evict();
        Admit(file.Length);
        _baseline=PrivateBytes();
        // Load verified bytes, not an external-data path.
        var bytes=new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        using var options=new SessionOptions {
            IntraOpNumThreads=2,InterOpNumThreads=1,
            EnableCpuMemArena=false,EnableMemoryPattern=false,
            GraphOptimizationLevel=GraphOptimizationLevel.ORT_ENABLE_BASIC };
        InferenceSession? candidate=null;
        bool directML=false;
        try
        {
            #if SUBJECT_DIRECTML
            if(allowGpu && OperatingSystem.IsWindows() && !_directMLFailed &&
                Environment.GetEnvironmentVariable("CRYPTICVIDEO_SUBJECT_CPU")!="1")
            {
                try
                {
                    using var gpu=new SessionOptions {
                        IntraOpNumThreads=2,InterOpNumThreads=1,
                        EnableCpuMemArena=false,EnableMemoryPattern=false,
                        ExecutionMode=ExecutionMode.ORT_SEQUENTIAL,
                        GraphOptimizationLevel=GraphOptimizationLevel.ORT_ENABLE_BASIC };
                    gpu.AppendExecutionProvider_DML(0);
                    candidate=new InferenceSession(bytes,gpu);
                    directML=true;
                }
                catch(Exception ex) when(ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
                { _directMLFailed=true; DiagnosticsLog.LogIgnored("Subject DirectML initialization; using CPU",ex); }
            }
#endif
            token.ThrowIfCancellationRequested();
            candidate ??= new InferenceSession(bytes,options);
            ValidateMetadata(candidate);
            token.ThrowIfCancellationRequested();
            if(PrivateBytes()-_baseline>MaxSessionEstimate || UnderPressure())
                throw new InvalidOperationException("Subject model exceeds the memory budget.");
            _session=candidate;candidate=null;_identity=identity;_usingDirectML=directML;
            _loads++;_lastUse=Stopwatch.GetTimestamp();
            return _session;
        }
        finally {candidate?.Dispose();}
    }

    private static void ValidateMetadata(InferenceSession session)
    {
        const int side=SubjectIsolationService.Side;
        if(session.InputMetadata.Count!=1 || session.OutputMetadata.Count==0)
            throw new InvalidOperationException("Expected one RGB input and a foreground output.");
        var input=session.InputMetadata.First().Value;var shape=input.Dimensions;
        if(input.ElementType!=typeof(float) || shape.Length!=4 ||
            (shape[0]!=1 && shape[0]!=-1) || shape[1]!=3 || shape[2]!=side || shape[3]!=side)
            throw new InvalidOperationException("Model must accept float32 [1,3,320,320] RGB.");
        var output=session.OutputMetadata.First().Value;var dims=output.Dimensions;
        if(output.ElementType!=typeof(float) || dims.Length!=4 ||
            (dims[0]!=1 && dims[0]!=-1) || dims[1]!=1 || dims[2]!=side || dims[3]!=side)
            throw new InvalidOperationException("Expected first fused float32 [1,1,320,320] foreground output.");
    }

    private static void Evict()
    {
        var old=_session;_session=null;_identity=null;_usingDirectML=false;
        if(old is not null){old.Dispose();_evictions++;}
    }

    internal static void Clear()
    {
        lock(Gate)Evict();
    }

    private static void TrimIdle()
    {
        if(!Monitor.TryEnter(Gate))return;
        try
        {
            if(_session is not null &&
                (UnderPressure() || Stopwatch.GetElapsedTime(_lastUse)>=TimeSpan.FromMinutes(2)))Evict();
        }
        catch(Exception ex){DiagnosticsLog.LogIgnored("Subject model idle trim",ex);}
        finally {Monitor.Exit(Gate);}
    }
}
