using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Binary request/reply session owned exclusively by an audio
/// lookahead producer. Timeouts kill the worker tree even if native code
/// hangs or a pipe cancellation is not honoured by the OS.</summary>
internal interface IVst3StreamingSession : IDisposable
{
    int Latency { get; }
    Task<byte[]> ProcessAsync(byte[] input, CancellationToken token);
    Task CompleteAsync(CancellationToken token);
}

internal sealed class Vst3StreamSession : IVst3StreamingSession
{
    private readonly ChildProcess _child;
    private readonly byte[] _header = new byte[4];
    public int Latency { get; }

    private Vst3StreamSession(ChildProcess child, int latency)
    {
        _child = child;
        Latency = latency;
    }

    internal static async Task<Vst3StreamSession> OpenAsync(
        IReadOnlyList<Vst3EffectInstance> chain, double origin, CancellationToken token)
    {
        if (!Vst3HostClient.Available)
            throw new InvalidOperationException("Install the updated isolated VST3 worker to preview this effect.");
        if (!Vst3EffectRules.Valid(chain) || !chain.Any(e => e.Active))
            throw new InvalidDataException("Invalid VST3 streaming chain.");
        var config = Path.Combine(Path.GetTempPath(), "crypticvideo-vst3-stream-" +
            Guid.NewGuid().ToString("N") + ".json");
        ChildProcess? child = null;
        try
        {
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(chain), token);
            var info = new ProcessStartInfo(Vst3HostClient.Executable!)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "stream", config, origin.ToString("R", CultureInfo.InvariantCulture) })
                info.ArgumentList.Add(arg);
            child = ChildProcess.Start(info, "VST3 streaming worker", token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            using var kill = limit.Token.Register(() => ChildProcess.Kill(child.Process));
            var handshake = new byte[8];
            try
            {
                await child.Process.StandardOutput.BaseStream.ReadExactlyAsync(handshake, limit.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                throw await FailureAsync(child, "VST3 streaming initialization failed (rebuild the worker if necessary)", ex);
            }
            var latency = BinaryPrimitives.ReadInt32LittleEndian(handshake.AsSpan(4));
            if (BinaryPrimitives.ReadInt32LittleEndian(handshake) != Vst3StreamingProtocol.Magic ||
                latency < 0 || latency > Vst3StreamingProtocol.MaxLatency)
                throw new InvalidDataException("Unsupported VST3 streaming worker protocol or invalid latency.");
            return new Vst3StreamSession(child, latency);
        }
        catch
        {
            child?.Dispose();
            throw;
        }
        finally { Vst3HostClient.SafeDelete(config); }
    }

    public async Task<byte[]> ProcessAsync(byte[] input, CancellationToken token)
    {
        var frames = input.Length / Vst3StreamingProtocol.FrameBytes;
        if (frames < 1 || frames > Vst3StreamingProtocol.BlockFrames ||
            input.Length != frames * Vst3StreamingProtocol.FrameBytes)
            throw new ArgumentException("Invalid VST3 PCM block.", nameof(input));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        using var kill = limit.Token.Register(() => ChildProcess.Kill(_child.Process));
        try
        {
            var stdin = _child.Process.StandardInput.BaseStream;
            var stdout = _child.Process.StandardOutput.BaseStream;
            BinaryPrimitives.WriteInt32LittleEndian(_header, frames);
            await stdin.WriteAsync(_header, limit.Token);
            await stdin.WriteAsync(input, limit.Token);
            await stdin.FlushAsync(limit.Token);
            await stdout.ReadExactlyAsync(_header, limit.Token);
            if (BinaryPrimitives.ReadInt32LittleEndian(_header) != frames)
                throw new IOException("Invalid VST3 block response.");
            var result = new byte[input.Length];
            await stdout.ReadExactlyAsync(result, limit.Token);
            return result;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw await FailureAsync(_child, "VST3 streaming processing failed", ex);
        }
    }

    public async Task CompleteAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        using var kill = limit.Token.Register(() => ChildProcess.Kill(_child.Process));
        try
        {
            Array.Clear(_header);
            await _child.Process.StandardInput.BaseStream.WriteAsync(_header, limit.Token);
            await _child.Process.StandardInput.BaseStream.FlushAsync(limit.Token);
            await _child.WaitForSuccessAsync("VST3 worker did not close cleanly", limit.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw await FailureAsync(_child, "VST3 streaming shutdown failed", ex);
        }
    }

    private static async Task<Exception> FailureAsync(ChildProcess child, string message, Exception cause)
    {
        ChildProcess.Kill(child.Process);
        var detail = "";
        try { detail = await child.Errors.WaitAsync(TimeSpan.FromMilliseconds(250)); }
        catch (TimeoutException) { }
        return new InvalidOperationException(ChildProcess.Failure(message, detail), cause);
    }

    public void Dispose() => _child.Dispose();
}
