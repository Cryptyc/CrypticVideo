using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Project v27: keep a readable outer document while writing
/// each mask as compact JSON. Vertices use lossless numeric tuples;
/// the reader also accepts all previous object-shaped vertices.</summary>
internal sealed class CompactProjectMaskConverter : JsonConverter<ClipMask>
{
    private static readonly JsonSerializerOptions Compact=new()
    {
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive=true,
        Converters={new VertexConverter()}
    };
    internal static readonly JsonSerializerOptions DocumentOptions=new()
    {PropertyNameCaseInsensitive=true,Converters={new CompactProjectMaskConverter()}};
    internal static byte[] Encode(ClipMask mask)=>JsonSerializer.SerializeToUtf8Bytes(mask,Compact);
    public override ClipMask? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>
        JsonSerializer.Deserialize<ClipMask>(ref reader,Compact);
    public override void Write(Utf8JsonWriter writer,ClipMask value,JsonSerializerOptions options)=>
        writer.WriteRawValue(Encode(value),skipInputValidation:true);

    private sealed class VertexConverter : JsonConverter<MaskVertex>
    {
        private static readonly JsonSerializerOptions Legacy=new(){PropertyNameCaseInsensitive=true};
        public override MaskVertex? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
        {
            if(reader.TokenType==JsonTokenType.StartObject)
                return JsonSerializer.Deserialize<MaskVertex>(ref reader,Legacy);
            if(reader.TokenType!=JsonTokenType.StartArray)throw new JsonException("Invalid mask vertex.");
            var values=new double?[7];int count=0;
            while(reader.Read() && reader.TokenType!=JsonTokenType.EndArray)
            {
                if(count==7 || (reader.TokenType!=JsonTokenType.Number && reader.TokenType!=JsonTokenType.Null))
                    throw new JsonException("Invalid mask vertex tuple.");
                values[count++]=reader.TokenType==JsonTokenType.Null?null:reader.GetDouble();
            }
            if(reader.TokenType!=JsonTokenType.EndArray || count is not (2 or 6 or 7) ||
                values.Take(Math.Min(count,6)).Any(v=>v is null))
                throw new JsonException("Invalid mask vertex tuple.");
            return new MaskVertex(values[0]!.Value,values[1]!.Value,
                values[2]??0,values[3]??0,values[4]??0,values[5]??0,values[6]);
        }
        public override void Write(Utf8JsonWriter writer,MaskVertex v,JsonSerializerOptions options)
        {
            writer.WriteStartArray();writer.WriteNumberValue(v.X);writer.WriteNumberValue(v.Y);
            if(v.HasHandles || v.EdgeFeather.HasValue)
            {
                writer.WriteNumberValue(v.InX);writer.WriteNumberValue(v.InY);
                writer.WriteNumberValue(v.OutX);writer.WriteNumberValue(v.OutY);
                if(v.EdgeFeather is { } feather)writer.WriteNumberValue(feather);
            }
            writer.WriteEndArray();
        }
    }
}

/// <summary>Reserve half the existing 32 MiB project envelope for all
/// non-mask data. Account for every mask across every sequence and reject
/// increasing edits before publishing history. Existing oversized projects
/// remain readable and may be reduced or saved if the hard limit permits.</summary>
internal static class ProjectMaskStorageBudget
{
    internal const long Limit=16L*1024*1024;
    private sealed record Size(long Bytes);
    private static readonly ConditionalWeakTable<ClipMask,Size> Sizes=new();

    internal static long Bytes(IEnumerable<ClipMask> masks)=>masks.Sum(mask=>
        Sizes.GetValue(mask,m=>new Size(CompactProjectMaskConverter.Encode(m).LongLength+64)).Bytes);

    internal static void Validate(EditorProject project,TimelineState before,TimelineState after)
    {
        var other=project.Sequences.Where(s=>s.Id!=after.SequenceId)
            .SelectMany(s=>s.Clips).Sum(c=>Bytes(c.Masks));
        var old=other+before.Clips.Sum(c=>c.MaskStorageBytes);
        var next=other+after.Clips.Sum(c=>c.MaskStorageBytes);
        if(next<=old)return;
        if(next>Limit)
            throw new InvalidOperationException(
                $"Project mask storage would exceed {Limit/(1024*1024)} MiB. Reduce generated tracking keys, contour detail or mask count before adding more animation.");
        try
        {
            const long reserve=1024L*1024;
            var nonMask=ProjectFileService.MeasureWithoutMasks(project);
            if(nonMask+next+reserve>ProjectFileService.MaximumProjectBytes)
                throw new InvalidOperationException("The new mask data would leave insufficient room in the project file. Reduce tracking data or split the project.");
        }
        catch(InvalidDataException ex)
        {
            throw new InvalidOperationException("The project has no remaining storage for new mask data.",ex);
        }
    }
}
