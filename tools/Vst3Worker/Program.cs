using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Vst3;
using NAudio.Wave;
using CrypticVideo.Models;
using CrypticVideo.Services;

// This is a separate executable so a native VST 3 exception or access
// violation cannot crash the Avalonia editor. Every invocation runs with
// a hard timeout and a per-run temporary output owned by the editor.
try
{
    if (args.Length == 0) throw new ArgumentException(
        "Usage: scan [folder] | inspect <module.vst3> | process <input.wav> " +
        "<output.wav> <chain.json> <automation-start-seconds> | preset <plugin.json> <file.vstpreset>");
    switch (args[0].ToLowerInvariant())
    {
        case "scan":
            var entries = args.Length >= 2
                ? Vst3PluginScanner.EnumerateIn(args[1])
                : Vst3PluginScanner.EnumerateInstalled();
            Console.Write(JsonSerializer.Serialize(entries
                .Select(e => new { e.Path, e.Name }).ToArray()));
            break;
        case "inspect":
            if (args.Length != 2) throw new ArgumentException("inspect requires path");
            using (var module = Vst3Module.Load(args[1]))
            {
                var plugins = module.GetClasses().Where(c => c.IsEffect).Select(c =>
                    new { c.ClassId, c.Name, c.Vendor, c.Version }).ToArray();
                Console.Write(JsonSerializer.Serialize(plugins));
            }
            break;
        case "parameters":
            if (args.Length != 3)
                throw new ArgumentException("parameters requires path and class ID");
            using (var module = Vst3Module.Load(args[1]))
            using (var plugin = OpenForEditing(module, args[2]))
            {
                Console.Write(JsonSerializer.Serialize(plugin.Parameters.Select(p =>
                    new { p.Id, p.Title, p.Units, p.NormalizedValue,
                          p.IsReadOnly, p.CanAutomate, p.IsHidden }).ToArray()));
            }
            break;
        case "preset":
            if (args.Length != 3) throw new ArgumentException("preset requires config and file");
            var original = JsonSerializer.Deserialize<Vst3EffectInstance>(
                await File.ReadAllTextAsync(args[1])) ??
                throw new InvalidDataException("Invalid preset target");
            using (var module = Vst3Module.Load(original.ModulePath))
            using (var plugin = OpenForEditing(module, original.ClassId))
            {
                plugin.LoadPreset(args[2]);
                Console.Write(Convert.ToBase64String(plugin.SaveState()));
            }
            break;
        case "save-preset":
            if (args.Length != 3)
                throw new ArgumentException("save-preset requires config and output path");
            var saved = JsonSerializer.Deserialize<Vst3EffectInstance>(
                await File.ReadAllTextAsync(args[1])) ??
                throw new InvalidDataException("Invalid VST3 effect state");
            if (!Vst3EffectInstance.IsValid(saved))
                throw new InvalidDataException("Invalid VST3 effect descriptor");
            using (var module = Vst3Module.Load(saved.ModulePath))
            using (var plugin = OpenForEditing(module, saved.ClassId))
            {
                if (saved.StateBase64.Length > 0)
                    plugin.LoadState(Convert.FromBase64String(saved.StateBase64));
                foreach (var setting in saved.Parameters ??
                    Array.Empty<Vst3ParameterSetting>())
                    if (plugin.Parameters.TryGetById(setting.ParameterId,
                        out var parameter) && !parameter.IsReadOnly)
                        parameter.NormalizedValue = setting.Value;
                plugin.SavePreset(args[2]);
                Console.Write("OK");
            }
            break;
        case "stream":
            if (args.Length is < 3 or > 4 || (args.Length == 4 && args[3] != "6") ||
                !double.TryParse(args[2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var streamStart) ||
                !double.IsFinite(streamStart) || streamStart < 0)
                throw new ArgumentException("stream requires chain.json and automation origin");
            var streamChain = JsonSerializer.Deserialize<Vst3EffectInstance[]>(
                File.ReadAllText(args[1])) ?? throw new InvalidDataException("Invalid chain JSON");
            if (!Vst3EffectRules.Valid(streamChain) || !streamChain.Any(e => e.Active))
                throw new InvalidDataException("Invalid streaming VST3 chain");
            StreamChain(streamChain, streamStart, args.Length == 4 ? 6 : 2);
            break;
        case "process":
            if (args.Length is < 5 or > 7)
                throw new ArgumentException("process requires input.wav output.wav config.json start [2|6] [recover-preview]");
            var channels = args.Length >= 6 && int.TryParse(args[5], out var parsedChannels) ? parsedChannels : args.Length == 5 ? 2 : 0;
            if (channels is not (2 or 6) || (args.Length == 7 && args[6] != "recover-preview"))
                throw new ArgumentException("Invalid offline audio channel count or recovery mode.");
            if (!double.TryParse(args[4], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var start) ||
                !double.IsFinite(start) || start < 0)
                throw new ArgumentException("Invalid automation clock");
            var chain = JsonSerializer.Deserialize<Vst3EffectInstance[]>(
                await File.ReadAllTextAsync(args[3])) ??
                throw new InvalidDataException("Invalid chain JSON");
            if (!Vst3EffectRules.Valid(chain))
                throw new InvalidDataException("Invalid VST 3 effect chain");
            ProcessFile(args[1], args[2], chain, start, channels, args.Length == 7);
            break;
        default:
            throw new ArgumentException("Unknown VST3 worker command");
    }
}
catch (Exception e)
{
    // No process or native stack traces are exposed to the GUI by default.
    Console.Error.WriteLine("VST3 worker error: " + e.Message);
    Environment.ExitCode = 2;
}

static Vst3Plugin Open(Vst3Module module, string classId, int channels = 2)
{
    var clazz = module.GetClasses().FirstOrDefault(info =>
        info.IsEffect && string.Equals(info.ClassId, classId,
            StringComparison.OrdinalIgnoreCase)) ??
        throw new InvalidOperationException(
            "The saved VST 3 effect class was not found in this module.");
    var plugin = module.CreatePlugin(clazz, 48000, 512, channels);
    if (plugin.IsInstrument || plugin.InputChannelCount != channels ||
        plugin.OutputChannelCount != channels)
    {
        plugin.Dispose();
        throw new NotSupportedException(
            "The effect did not accept the requested equal input/output layout (stereo or 5.1); instruments are unsupported.");
    }
    return plugin;
}

static Vst3Plugin OpenForEditing(Vst3Module module, string classId)
{
    try { return Open(module, classId); }
    catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
    { return Open(module, classId, 6); }
}

// Keep creation, processing and teardown on one native host thread.
// File I/O is synchronous in this isolated worker, never the editor UI.
static void ProcessFile(string source, string destination,
    IReadOnlyList<Vst3EffectInstance> chain, double startSeconds, int channels, bool recoverPreview)
{
    var frameBytes = channels * 4;
    var active = chain.Where(effect => effect.Active).ToArray();
    using var reader = File.OpenRead(source);
    var lengthSamples = Vst3PcmWave.ReadHeader(reader, channels);
    var dataOffset = reader.Position;
    using var recoveryReader = recoverPreview ? File.OpenRead(source) : null;
    var opened = new List<(Vst3Module Module, Vst3Plugin Plugin,
        Vst3EffectInstance Config)>();
    try
    {
        foreach (var effect in active)
        {
            var module = Vst3Module.Load(effect.ModulePath);
            Vst3Plugin plugin;
            try { plugin = Open(module, effect.ClassId, channels); }
            catch { module.Dispose(); throw; }
            try
            {
                if (effect.StateBase64.Length > 0)
                    plugin.LoadState(Convert.FromBase64String(effect.StateBase64));
                foreach (var value in effect.Parameters ?? Array.Empty<Vst3ParameterSetting>())
                {
                    if (plugin.Parameters.TryGetById(value.ParameterId, out var parameter) &&
                        !parameter.IsReadOnly)
                        parameter.NormalizedValue = value.At(startSeconds);
                }
                opened.Add((module, plugin, effect));
            }
            catch { plugin.Dispose(); module.Dispose(); throw; }
        }
        using var writer = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var header = Vst3PcmWave.WriteHeader(writer, lengthSamples, channels);
        var bytes = new byte[512 * frameBytes];
        var a = new float[512 * channels];
        var b = new float[512 * channels];
        var settings = opened.Select(item => item.Config.Parameters?.ToArray() ??
            Array.Empty<Vst3ParameterSetting>()).ToArray();
        var prefix = InitialLatencies(opened, channels);
        var initialLatency = prefix[^1];
        byte[] Dry(long position, int count)
        {
            var dry = new byte[checked(count * frameBytes)];
            recoveryReader!.Position = checked(dataOffset + position * frameBytes);
            recoveryReader.ReadExactly(dry);
            return dry;
        }
        var compensation = new Vst3AdaptiveDelay(lengthSamples, initialLatency, channels,
            recoverPreview ? Dry : null);
        long consumed = 0;
        void Block(int frames, bool silence)
        {
            if (frames == 0) return;
            if (!silence)
            {
                reader.ReadExactly(bytes.AsSpan(0, frames * frameBytes));
                MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, frames * frameBytes))
                    .CopyTo(a);
            }
            else Array.Clear(a, 0, frames * channels);

            ProcessNativeBlock(opened, settings, ref a, ref b, frames, startSeconds,
                compensation.Processed, prefix, channels);
            var wet = compensation.Map(MemoryMarshal.AsBytes(a.AsSpan(0, frames * channels)).ToArray(),
                prefix[^1]);
            if (wet.Length > 0) writer.Write(wet, 0, wet.Length);
        }
        while (consumed < lengthSamples)
        {
            var frames = (int)Math.Min(Vst3StreamingProtocol.BlockFrames, lengthSamples - consumed);
            Block(frames, false);
            consumed += frames;
        }
        while (compensation.FlushFrames is var frames && frames > 0)
        {
            if (compensation.Processed >= lengthSamples + Vst3StreamingProtocol.MaxLatency)
                throw new InvalidOperationException("VST3 latency flush did not finish");
            Block(frames, true);
        }
        writer.Flush();
        if (writer.Length - header != checked(lengthSamples * frameBytes))
            throw new InvalidDataException("VST3 output sample count differs from input.");
        Console.Write(JsonSerializer.Serialize(new
        {
            Frames = lengthSamples, SampleRate = 48000,
            LatencySamples = initialLatency, Effects = opened.Count, Channels = channels,
            RecoveredFrames = compensation.RecoveredFrames
        }));
    }
    finally
    {
        for (var i = opened.Count - 1; i >= 0; i--)
        {
            try { opened[i].Plugin.Dispose(); }
            finally { opened[i].Module.Dispose(); }
        }
    }
}

/// <summary>One worker/chain for a playback generation. All vendor calls
/// (including creation and destruction) run on this same synchronous thread.</summary>
static void StreamChain(IReadOnlyList<Vst3EffectInstance> chain, double origin, int channels)
{
    var frameBytes = Vst3StreamingProtocol.BytesPerFrame(channels);
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    // Managed plug-in logging must not corrupt the binary protocol.
    Console.SetOut(Console.Error);
    using var reader = new BinaryReader(input);
    using var writer = new BinaryWriter(output);
    var opened = new List<(Vst3Module Module, Vst3Plugin Plugin, Vst3EffectInstance Config)>();
    var defaults = new List<Dictionary<uint, double>>();
    try
    {
        foreach (var effect in chain.Where(e => e.Active))
        {
            var module = Vst3Module.Load(effect.ModulePath);
            Vst3Plugin? plugin = null;
            try
            {
                plugin = Open(module, effect.ClassId, channels);
                if (effect.StateBase64.Length > 0)
                    plugin.LoadState(Convert.FromBase64String(effect.StateBase64));
                defaults.Add(plugin.Parameters.Where(p => !p.IsReadOnly)
                    .ToDictionary(p => p.Id, p => p.NormalizedValue));
                foreach (var setting in effect.Parameters ?? Array.Empty<Vst3ParameterSetting>())
                    if (plugin.Parameters.TryGetById(setting.ParameterId, out var parameter) &&
                        !parameter.IsReadOnly)
                        parameter.NormalizedValue = setting.At(origin);
                opened.Add((module, plugin, effect));
            }
            catch
            {
                try { plugin?.Dispose(); } finally { module.Dispose(); }
                throw;
            }
        }

        var settings = opened.Select(item => item.Config.Parameters?.ToArray() ??
            Array.Empty<Vst3ParameterSetting>()).ToArray();
        var prefix = InitialLatencies(opened, channels);
        writer.Write(channels == 6 ? Vst3StreamingProtocol.SurroundMagic : Vst3StreamingProtocol.Magic);
        writer.Write(prefix[^1]);
        if (channels == 6) { writer.Write(channels); writer.Write(Vst3StreamingProtocol.SurroundMask); }
        writer.Flush();

        var a = new float[Vst3StreamingProtocol.BlockFrames * channels];
        var b = new float[a.Length];
        var bytes = new byte[Vst3StreamingProtocol.BlockFrames * frameBytes];
        long processed = 0;
        while (true)
        {
            int frames;
            try { frames = reader.ReadInt32(); }
            catch (EndOfStreamException) { break; }
            if (frames == 0) break;
            if (frames == Vst3StreamingProtocol.ParametersCommand)
            {
                var size = reader.ReadInt32();
                if (size <= 0 || size > Vst3StreamingProtocol.MaxParameterBytes)
                    throw new InvalidDataException("Invalid live parameter payload length.");
                var payload = reader.ReadBytes(size);
                if (payload.Length != size) throw new EndOfStreamException("Truncated live parameters.");
                var deltas = JsonSerializer.Deserialize<Vst3StreamingProtocol.ParameterDelta[]>(payload);
                if (deltas is null || deltas.Length > opened.Count || deltas.Any(d =>
                    d is null || d.Index < 0 || d.Index >= opened.Count ||
                    d.Settings is null || d.Settings.Length > 256 ||
                    !d.Settings.All(Vst3ParameterSetting.IsValid) ||
                    d.Settings.Select(p => p.ParameterId).Distinct().Count() != d.Settings.Length) ||
                    deltas.Select(d => d.Index).Distinct().Count() != deltas.Length)
                    throw new InvalidDataException("Invalid live VST3 parameter delta.");
                foreach (var delta in deltas)
                {
                    var i = delta.Index;
                    foreach (var old in settings[i])
                        if (!delta.Settings.Any(p => p.ParameterId == old.ParameterId) &&
                            defaults[i].TryGetValue(old.ParameterId, out var value) &&
                            opened[i].Plugin.Parameters.TryGetById(old.ParameterId, out var parameter) &&
                            !parameter.IsReadOnly)
                            parameter.NormalizedValue = value;
                    settings[i] = delta.Settings;
                }
                continue;
            }
            if (frames < 0 || frames > Vst3StreamingProtocol.BlockFrames)
                throw new InvalidDataException("Invalid VST3 streaming block length");
            var length = frames * frameBytes;
            input.ReadExactly(bytes.AsSpan(0, length));
            MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, length)).CopyTo(a);
            ProcessNativeBlock(opened, settings, ref a, ref b, frames, origin, processed, prefix, channels);
            writer.Write(frames);
            writer.Write(prefix[^1]);
            output.Write(MemoryMarshal.AsBytes(a.AsSpan(0, frames * channels)));
            output.Flush();
            processed += frames;
        }
    }
    finally
    {
        for (var i = opened.Count - 1; i >= 0; i--)
        {
            try { opened[i].Plugin.Dispose(); }
            finally { opened[i].Module.Dispose(); }
        }
    }
}


// Shared by offline export/prepared stems and persistent preview. Initial
// latency negotiation and per-stage automation must follow the same rules.
static int[] InitialLatencies(List<(Vst3Module Module, Vst3Plugin Plugin, Vst3EffectInstance Config)> opened, int channels = 2)
{
    int[] ReadLatencies() => Vst3StreamingProtocol.PrefixLatencies(
        opened.Select(item => (long)item.Plugin.LatencySamples));
    var silence = new float[Vst3StreamingProtocol.BlockFrames * channels];
    var discard = new float[silence.Length];
    Vst3StreamingProtocol.SettleInitialLatency(ReadLatencies, () =>
    {
        foreach (var item in opened)
        {
            Array.Clear(discard);
            item.Plugin.Process(silence.AsSpan(), discard.AsSpan(), Vst3StreamingProtocol.BlockFrames);
        }
    });
    return ReadLatencies();
}

static void ProcessNativeBlock(
    List<(Vst3Module Module, Vst3Plugin Plugin, Vst3EffectInstance Config)> opened,
    Vst3ParameterSetting[][] settings, ref float[] a, ref float[] b, int frames,
    double origin, long processed, int[] prefix, int channels = 2)
{
    prefix[0] = 0;
    for (var i = 0; i < opened.Count; i++)
    {
        var plugin = opened[i].Plugin;
        var clock = Vst3StreamingProtocol.AutomationTime(origin, processed, prefix[i]);
        foreach (var setting in settings[i])
            if (plugin.Parameters.TryGetById(setting.ParameterId, out var parameter) &&
                !parameter.IsReadOnly)
            {
                var value = setting.At(clock);
                if (Math.Abs(parameter.NormalizedValue - value) > 1e-9)
                    parameter.NormalizedValue = value;
            }
        Array.Clear(b, 0, frames * channels);
        plugin.Process(a.AsSpan(0, frames * channels), b.AsSpan(0, frames * channels), frames);
        var latency = (long)plugin.LatencySamples;
        if (latency < 0 || latency > Vst3StreamingProtocol.MaxLatency - prefix[i])
            throw new InvalidDataException("VST3 chain latency exceeds limit.");
        prefix[i + 1] = prefix[i] + (int)latency;
        (a, b) = (b, a);
    }
}
