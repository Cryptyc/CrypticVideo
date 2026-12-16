using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Disposable derived alpha results; never authoritative project data.</summary>
internal static class SubjectAnalysisCache
{
    internal static string PathFor(string source,(long Length,long WriteTicks) revision,double start,
        double duration,SequenceFrameRate rate,SubjectModelSettings model)
    {
        var identity=FormattableString.Invariant($"subject-v2-gpu-seed\n{Path.GetFullPath(source)}\n{revision.Length}\n{revision.WriteTicks}\n{start:R}\n{duration:R}\n{rate.Numerator}/{rate.Denominator}\n{model.Sha256}");
        return Path.Combine(PersistentCacheBudget.AnalysisDirectory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))+".subject.v2.bin");
    }
    internal static async Task<DenseSubjectMatte?> ReadAsync(string path,CancellationToken token)
    {
        try
        {
            await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(stream.Length is <=0 or >DenseSubjectCodec.MaxChars)throw new InvalidDataException("Invalid subject cache size.");
            var bytes=new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes,token);
            var matte=new DenseSubjectMatte(Encoding.ASCII.GetString(bytes));
            if(!DenseSubjectCodec.Valid(matte))throw new InvalidDataException("Invalid subject cache.");
            PersistentCacheBudget.Shared.Hit(path);return matte;
        }
        catch(Exception ex) when(ex is InvalidDataException || PersistentCacheBudget.Recoverable(ex))
        {PersistentCacheBudget.Shared.Miss();return null;}
    }
    internal static async Task PublishAsync(string path,DenseSubjectMatte matte,Func<bool> current,CancellationToken token)
    {
        try
        {
            await PersistentCacheBudget.Shared.PublishAsync(path,Encoding.ASCII.GetBytes(matte.Data),current,token);
        }
        catch(Exception ex) when(PersistentCacheBudget.Recoverable(ex))
        {PersistentCacheBudget.Shared.Skip();DiagnosticsLog.LogIgnored("AI analysis cache",ex);}
    }
}
