using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record Vst3ModuleCandidate(string Path, string Name)
{
    public override string ToString() => Name;
}
internal sealed record Vst3PluginClass(string ClassId, string Name,
    string Vendor, string Version)
{
    public override string ToString() => Name +
        (Vendor.Length == 0 ? "" : " — " + Vendor);
}
internal sealed record Vst3PluginParameter(uint Id, string Title,
    string Units, double NormalizedValue, bool IsReadOnly,
    bool CanAutomate, bool IsHidden);

/// <summary>
/// The GUI never loads a vendor DLL in-process. All class inspection,
/// preset deserialization and DSP run in a separate self-contained x64
/// worker with bounded execution time. Missing/crashing workers are
/// explicit failures; the exporter must never pretend dry audio is wet.
/// </summary>
internal static class Vst3HostClient
{
    private static readonly JsonSerializerOptions Json = new()
        { PropertyNameCaseInsensitive = true };

    internal static string? Executable
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable(
                "CRYPTICVIDEO_VST3_WORKER");
            var path = string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(AppContext.BaseDirectory, "Vst3",
                    "CrypticVideo.Vst3Worker.exe") : overridePath;
            return File.Exists(path) ? Path.GetFullPath(path) : null;
        }
    }

    internal static bool Available => OperatingSystem.IsWindows() &&
        Executable is not null;

    internal static async Task<IReadOnlyList<Vst3ModuleCandidate>> ScanAsync(
        string? directory = null, CancellationToken token = default)
    {
        var output = await RunAsync(directory is null
            ? new[] { "scan" } : new[] { "scan", directory },
            TimeSpan.FromSeconds(12), token);
        return JsonSerializer.Deserialize<Vst3ModuleCandidate[]>(output, Json) ??
            Array.Empty<Vst3ModuleCandidate>();
    }

    internal static async Task<IReadOnlyList<Vst3PluginClass>> InspectAsync(
        string path, CancellationToken token = default)
    {
        var output = await RunAsync(new[] { "inspect", path },
            TimeSpan.FromSeconds(8), token);
        return JsonSerializer.Deserialize<Vst3PluginClass[]>(output, Json) ??
            Array.Empty<Vst3PluginClass>();
    }

    internal static async Task<IReadOnlyList<Vst3PluginParameter>> ParametersAsync(
        Vst3EffectInstance effect, CancellationToken token = default)
    {
        var output = await RunAsync(new[] { "parameters", effect.ModulePath,
            effect.ClassId }, TimeSpan.FromSeconds(10), token);
        return JsonSerializer.Deserialize<Vst3PluginParameter[]>(output, Json) ??
            Array.Empty<Vst3PluginParameter>();
    }

    internal static async Task<string> PresetStateAsync(
        Vst3EffectInstance effect, string path, CancellationToken token = default)
    {
        var config = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(config,
                JsonSerializer.Serialize(effect), token);
            var state = (await RunAsync(new[] { "preset", config, path },
                TimeSpan.FromSeconds(20), token)).Trim();
            if (state.Length > 2_800_000)
                throw new InvalidDataException("VST3 preset state exceeds the size limit.");
            Convert.FromBase64String(state);
            return state;
        }
        finally { SafeDelete(config); }
    }

    internal static async Task SavePresetAsync(
        Vst3EffectInstance effect, string destination,
        CancellationToken token = default)
    {
        var config = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(config,
                JsonSerializer.Serialize(effect), token);
            // Never write a half-finished user preset on a plug-in crash.
            // Save to a temporary file in the destination directory and
            // atomically promote only after the worker exits successfully.
            var full = Path.GetFullPath(destination);
            var temporary = Path.Combine(Path.GetDirectoryName(full)!,
                ".crypticvideo-vst3-" + Guid.NewGuid().ToString("N") + ".vstpreset");
            try
            {
                await RunAsync(new[] { "save-preset", config, temporary },
                    TimeSpan.FromSeconds(30), token);
                if (!File.Exists(temporary) ||
                    new FileInfo(temporary).Length < 24)
                    throw new InvalidDataException("VST3 worker produced no valid preset.");
                File.Move(temporary, full, overwrite: true);
            }
            finally { SafeDelete(temporary); }
        }
        finally { SafeDelete(config); }
    }

    internal static async Task<long> ProcessWavAsync(string input, string output,
        IReadOnlyList<Vst3EffectInstance> chain, string workspace,
        double automationOrigin, double duration, CancellationToken token,
        int channels = 2, bool recoverPreview = false)
    {
        var expectedFrames = Vst3PcmWave.Frames(duration);
        Vst3PcmWave.Validate(input, expectedFrames, channels);
        Vst3PcmWave.CheckFreeSpace(output, expectedFrames, channels);
        var active = Vst3EffectRules.Active(chain);
        if (active.Count == 0)
            throw new ArgumentException("No enabled VST3 effects");
        if (!Vst3EffectRules.Valid(active))
            throw new InvalidDataException("Invalid VST3 effect state or automation.");
        var config = Path.Combine(workspace,
            "vst3-chain-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(config,
            JsonSerializer.Serialize(active), token);
        try
        {
            // Crash/hang isolation. A five-minute audio clip may take longer
            // than real time on a slow plug-in, but cannot hang forever.
            var timeout = TimeSpan.FromSeconds(Math.Clamp(
                duration * 10 + 30, 45, 24 * 3600));
            var args = new List<string> { "process", input, output, config,
                automationOrigin.ToString("R", CultureInfo.InvariantCulture) };
            if (channels != 2 || recoverPreview) args.Add(channels.ToString(CultureInfo.InvariantCulture));
            if (recoverPreview) args.Add("recover-preview");
            var response = await RunAsync(args, timeout, token);
            if (!File.Exists(output))
                throw new IOException("The VST3 worker did not produce output audio.");
            Vst3PcmWave.Validate(output, expectedFrames, channels);
            if (!recoverPreview) return 0;
            using var report = JsonDocument.Parse(response);
            if (!report.RootElement.TryGetProperty("RecoveredFrames", out var recovered) ||
                !recovered.TryGetInt64(out var frames) || frames < 0 || frames > Vst3AdaptiveDelay.MaximumRecoveryTotal)
                throw new InvalidDataException("Missing or invalid VST3 degraded-preview recovery report. Rebuild the worker.");
            return frames;
        }
        finally { SafeDelete(config); }
    }

    private static async Task<string> RunAsync(IReadOnlyList<string> args,
        TimeSpan timeout, CancellationToken token)
    {
        var executable = Executable ??
            throw new FileNotFoundException(
                "VST3 hosting is optional. Build/publish the isolated " +
                "CrypticVideo.Vst3Worker into the editor's Vst3 folder " +
                "(docs/VST3_AUDIO_PLUGINS.md).");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("VST3 hosting requires Windows x64.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // Audio stem preparation is finite, unlike realtime playback. Queue
        // before starting the execution clock so admission delay is not a hang.
        await using var child = await ChildProcess.StartScheduledAsync(info, "VST3 " + args[0],
            token, GlobalResourceManager.Priority.Visible, drainErrors: false,
            executionLimit: timeout);
        var process = child.Process;
        var execution = child.ExecutionToken;
        try
        {
            var result = process.StandardOutput.ReadToEndAsync(execution);
            var errors = process.StandardError.ReadToEndAsync(execution);
            await process.WaitForExitAsync(execution);
            child.ThrowIfStopped();
            var output = await result;
            var detail = await errors;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "VST3 worker failed (" + process.ExitCode + "): " +
                    (detail.Length > 1500 ? detail[..1500] : detail));
            return output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !child.JobCancelled)
        {
            throw new TimeoutException(
                "The VST3 worker exceeded its execution limit. Try bypassing the plug-in.");
        }
    }

    internal static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
