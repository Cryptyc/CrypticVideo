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
            using (var plugin = Open(module, args[2]))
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
            using (var plugin = Open(module, original.ClassId))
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
            using (var plugin = Open(module, saved.ClassId))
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
            if (args.Length != 3 ||
                !double.TryParse(args[2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var streamStart) ||
                !double.IsFinite(streamStart) || streamStart < 0)
                throw new ArgumentException("stream requires chain.json and automation origin");
            var streamChain = JsonSerializer.Deserialize<Vst3EffectInstance[]>(
                File.ReadAllText(args[1])) ?? throw new InvalidDataException("Invalid chain JSON");
            if (!Vst3EffectRules.Valid(streamChain) || !streamChain.Any(e => e.Active))
                throw new InvalidDataException("Invalid streaming VST3 chain");
            StreamChain(streamChain, streamStart);
            break;
        case "process":
            if (args.Length != 5)
                throw new ArgumentException("process requires input.wav output.wav config.json start");
            if (!double.TryParse(args[4], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var start) ||
                !double.IsFinite(start) || start < 0)
                throw new ArgumentException("Invalid automation clock");
            var chain = JsonSerializer.Deserialize<Vst3EffectInstance[]>(
                await File.ReadAllTextAsync(args[3])) ??
                throw new InvalidDataException("Invalid chain JSON");
            if (!Vst3EffectRules.Valid(chain))
                throw new InvalidDataException("Invalid VST 3 effect chain");
            await ProcessAsync(args[1], args[2], chain, start);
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

static Vst3Plugin Open(Vst3Module module, string classId)
{
    var clazz = module.GetClasses().FirstOrDefault(info =>
        info.IsEffect && string.Equals(info.ClassId, classId,
            StringComparison.OrdinalIgnoreCase)) ??
        throw new InvalidOperationException(
            "The saved VST 3 effect class was not found in this module.");
    var plugin = module.CreatePlugin(clazz, 48000, 512);
    if (plugin.IsInstrument || plugin.InputChannelCount != 2 ||
        plugin.OutputChannelCount != 2)
    {
        plugin.Dispose();
        throw new NotSupportedException(
            "This host supports stereo effect plug-ins only (not instruments or MIDI).");
    }
    return plugin;
}

static async Task ProcessAsync(string source, string destination,
    IReadOnlyList<Vst3EffectInstance> chain, double startSeconds)
{
    var active = chain.Where(effect => effect.Active).ToArray();
    using var reader = new WaveFileReader(source);
    if (reader.WaveFormat.SampleRate != 48000 ||
        reader.WaveFormat.Channels != 2 ||
        reader.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat ||
        reader.WaveFormat.BitsPerSample != 32)
        throw new InvalidDataException(
            "VST3 input must be 48kHz stereo IEEE float WAV.");
    var lengthSamples = reader.Length / 8;
    var wave = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    var opened = new List<(Vst3Module Module, Vst3Plugin Plugin,
        Vst3EffectInstance Config)>();
    try
    {
        foreach (var effect in active)
        {
            var module = Vst3Module.Load(effect.ModulePath);
            Vst3Plugin plugin;
            try { plugin = Open(module, effect.ClassId); }
            catch { module.Dispose(); throw; }
            try
            {
                if (effect.StateBase64.Length > 0)
                    plugin.LoadState(Convert.FromBase64String(effect.StateBase64));
                foreach (var value in effect.Parameters ?? Array.Empty<Vst3ParameterSetting>())
                {
                    if (plugin.Parameters.TryGetById(value.ParameterId, out var parameter) &&
                        !parameter.IsReadOnly)
                        parameter.NormalizedValue = value.Value;
                }
                opened.Add((module, plugin, effect));
            }
            catch { plugin.Dispose(); module.Dispose(); throw; }
        }
        using var writer = new WaveFileWriter(destination, wave);
        var bytes = new byte[512 * 8];
        var a = new float[512 * 2];
        var b = new float[512 * 2];
        var written = 0L;
        var consumed = 0L;
        var latency = opened.Sum(p => (long)p.Plugin.LatencySamples);
        // Bound pathological latency reports. Length stays sample-exact
        // regardless of the plug-in's internal block buffering.
        if (latency > 48000 * 10)
            throw new InvalidOperationException("VST3 latency exceeds ten seconds");
        var skipped = 0L;
        async Task Block(int frames, bool silence)
        {
            if (frames == 0) return;
            if (!silence)
            {
                var remainingBytes = frames * 8;
                var offset = 0;
                while (remainingBytes > 0)
                {
                    var read = await reader.ReadAsync(
                        bytes.AsMemory(offset, remainingBytes));
                    if (read <= 0) throw new EndOfStreamException("Truncated source audio");
                    offset += read;
                    remainingBytes -= read;
                }
                MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, frames * 8))
                    .CopyTo(a);
            }
            else Array.Clear(a, 0, frames * 2);

            var clock = startSeconds + consumed / 48000d;
            foreach (var (module, plugin, effect) in opened)
            {
                foreach (var setting in effect.Parameters ??
                    Array.Empty<Vst3ParameterSetting>())
                {
                    if (plugin.Parameters.TryGetById(setting.ParameterId,
                            out var parameter) && !parameter.IsReadOnly &&
                        setting.Keys is { Count: > 0 })
                        parameter.NormalizedValue = setting.At(clock);
                }
                plugin.Process(a.AsSpan(0, frames * 2), b.AsSpan(0, frames * 2), frames);
                (a, b) = (b, a);
            }
            var frameOffset = (int)Math.Min(frames, latency - skipped);
            skipped += frameOffset;
            var writable = (int)Math.Min(frames - frameOffset,
                lengthSamples - written);
            if (writable > 0)
            {
                var floats = a.AsSpan(frameOffset * 2, writable * 2);
                var output = MemoryMarshal.AsBytes(floats);
                writer.Write(output);
                written += writable;
            }
            consumed += frames;
        }
        while (consumed < lengthSamples)
            await Block((int)Math.Min(512, lengthSamples - consumed), false);
        while (written < lengthSamples)
        {
            if (consumed > lengthSamples + latency + 512)
                throw new InvalidOperationException("Latency flush did not finish");
            await Block((int)Math.Min(512, lengthSamples - written), true);
        }
        writer.Flush();
        Console.Write(JsonSerializer.Serialize(new
        {
            Frames = written, SampleRate = 48000,
            LatencySamples = latency, Effects = opened.Count
        }));
    }
    finally
    {
        for (var i = opened.Count - 1; i >= 0; i--)
        {
            opened[i].Plugin.Dispose();
            opened[i].Module.Dispose();
        }
    }
}

/// <summary>One worker/chain for a playback generation. All vendor calls
/// (including creation and destruction) run on this same synchronous thread.</summary>
static void StreamChain(IReadOnlyList<Vst3EffectInstance> chain, double origin)
{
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
                plugin = Open(module, effect.ClassId);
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
        int[] ReadLatencies() => Vst3StreamingProtocol.PrefixLatencies(
            opened.Select(item => (long)item.Plugin.LatencySamples));
        var silence = new float[Vst3StreamingProtocol.BlockFrames * 2];
        var discard = new float[silence.Length];
        Vst3StreamingProtocol.SettleInitialLatency(ReadLatencies, () =>
        {
            // Process only silence, separately in each effect. These
            // blocks precede the transport and never advance automation
            // or the editor's sample counter.
            foreach (var item in opened)
            {
                Array.Clear(discard);
                item.Plugin.Process(silence.AsSpan(), discard.AsSpan(),
                    Vst3StreamingProtocol.BlockFrames);
            }
        });
        var prefix = ReadLatencies();
         writer.Write(Vst3StreamingProtocol.Magic);
        writer.Write(prefix[^1]);
        writer.Flush();

        var a = new float[Vst3StreamingProtocol.BlockFrames * 2];
        var b = new float[a.Length];
        var bytes = new byte[Vst3StreamingProtocol.BlockFrames * Vst3StreamingProtocol.FrameBytes];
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
            var length = frames * Vst3StreamingProtocol.FrameBytes;
            input.ReadExactly(bytes.AsSpan(0, length));
            MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, length)).CopyTo(a);
            // Refresh the prefix as each upstream processor completes:
            // later automation uses the latency of the actual input block.
            prefix[0] = 0;
            for (var i = 0; i < opened.Count; i++)
            {
                var (_, plugin, _) = opened[i];
                var clock = Vst3StreamingProtocol.AutomationTime(origin, processed, prefix[i]);
                foreach (var setting in settings[i])
                    if (plugin.Parameters.TryGetById(setting.ParameterId, out var parameter) &&
                        !parameter.IsReadOnly)
                    {
                        var value = setting.At(clock);
                        if (Math.Abs(parameter.NormalizedValue - value) > 1e-9)
                            parameter.NormalizedValue = value;
                    }
                Array.Clear(b, 0, frames * 2);
                plugin.Process(a.AsSpan(0, frames * 2), b.AsSpan(0, frames * 2), frames);
                var latency = (long)plugin.LatencySamples;
                if (latency < 0 || latency > Vst3StreamingProtocol.MaxLatency - prefix[i])
                    throw new InvalidDataException("VST3 chain latency exceeds limit.");
                prefix[i + 1] = prefix[i] + (int)latency;
                (a, b) = (b, a);
            }
            writer.Write(frames);
            writer.Write(prefix[^1]);
            output.Write(MemoryMarshal.AsBytes(a.AsSpan(0, frames * 2)));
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
