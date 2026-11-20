using System.Diagnostics;
using NAudio;
using NAudio.Wave;

namespace CrypticVideo.Services;

/// <summary>
/// Captures microphone PCM without feeding it back into the speakers (avoids
/// feedback while the timeline plays as a reference). NAudio owns the device
/// callback; only short WAV writes and peak analysis happen on that thread.
/// </summary>
internal sealed class VoiceoverRecordingService
{
    private readonly object _gate = new();
    private readonly WaveInEvent _input;
    private readonly WaveFileWriter _writer;
    private readonly TaskCompletionSource<Exception?> _finished =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _bytes;
    private long _startTicks;
    private int _peak;
    private int _stopping;
    private volatile Exception? _writeError;

    private const int SampleRate = 48000;
    private const int BlockAlign = 2; // 16-bit mono PCM

    internal string FilePath { get; }
    /// <summary>
    /// Completes when the device stops for any reason, including a disk
    /// write failure or an unplugged microphone mid-take.
    /// </summary>
    internal Task<Exception?> Stopped => _finished.Task;
    internal double DurationSeconds => Interlocked.Read(ref _bytes) /
        (double)(SampleRate * BlockAlign);
    internal double ElapsedSeconds => _startTicks == 0 ? 0 :
        Stopwatch.GetElapsedTime(_startTicks).TotalSeconds;
    internal double Peak => Interlocked.Exchange(ref _peak, 0) / 32768.0;

    internal static IReadOnlyList<(int Device, string Name)> InputDevices()
    {
        var result = new List<(int, string)>();
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            try { result.Add((i, WaveInEvent.GetCapabilities(i).ProductName)); }
            catch (MmException) { /* Device unplugged while enumerating. */ }
        }
        return result;
    }

    internal VoiceoverRecordingService(int device, string filePath)
    {
        FilePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        _input = new WaveInEvent
        {
            DeviceNumber = device,
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 40,
            NumberOfBuffers = 4
        };
        try
        {
            _writer = new WaveFileWriter(FilePath, _input.WaveFormat);
        }
        catch
        {
            _input.Dispose();
            throw;
        }
        _input.DataAvailable += (_, e) =>
        {
            if (_writeError is not null)
                return;
            try
            {
                lock (_gate)
                {
                    _writer.Write(e.Buffer, 0, e.BytesRecorded);
                    Interlocked.Add(ref _bytes, e.BytesRecorded);
                }
                var maximum = 0;
                for (var i = 0; i + 1 < e.BytesRecorded; i += 2)
                    maximum = Math.Max(maximum,
                        Math.Abs((int)BitConverter.ToInt16(e.Buffer, i)));
                // A moving meter, not an RMS or calibrated LUFS reading.
                Interlocked.Exchange(ref _peak, maximum);
            }
            catch (Exception ex)
            {
                _writeError = ex;
                _ = Task.Run(() =>
                {
                    try { _input.StopRecording(); }
                    catch { /* RecordingStopped or StopAsync reports failure. */ }
                });
            }
        };
        _input.RecordingStopped += (_, e) =>
            _finished.TrySetResult(e.Exception ?? _writeError);
        try
        {
            _startTicks = Stopwatch.GetTimestamp();
            _input.StartRecording();
        }
        catch
        {
            _writer.Dispose();
            _input.Dispose();
            try { File.Delete(FilePath); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>
    /// Stops once, awaits the device's final callback, then closes the RIFF
    /// header. Never delete the file until the recording thread has exited.
    /// </summary>
    internal async Task<double> StopAsync(bool discard)
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0)
        {
            try { _input.StopRecording(); }
            catch (Exception ex) { _finished.TrySetResult(ex); }
        }
        var error = await _finished.Task.ConfigureAwait(false);
        try
        {
            lock (_gate) _writer.Dispose();
        }
        finally { _input.Dispose(); }
        if (discard || error is not null)
        {
            try { File.Delete(FilePath); } catch (IOException) { }
        }
        if (error is not null && !discard)
            throw new IOException("Microphone capture failed.", error);
        return DurationSeconds;
    }
}
