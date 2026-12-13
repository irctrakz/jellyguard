using System.Text.Json;
using Json.Schema;

namespace Wgslirp.Protocol;

public static class ProtocolSchema
{
    private static readonly JsonSchema Schema = Load();

    public static bool IsValid(JsonElement value) => Schema.Evaluate(value).IsValid;

    private static JsonSchema Load()
    {
        using Stream stream = typeof(ProtocolSchema).Assembly
            .GetManifestResourceStream("Wgslirp.Protocol.v1.schema.json")
            ?? throw new InvalidOperationException("Embedded helper protocol schema is missing.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd());
    }
}
