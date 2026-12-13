using System.Text.Json;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

/// <summary>Build-time release pins embedded from the packaging dependency manifest.</summary>
internal static class HelperBundle
{
    private static readonly JsonElement Release = Load();
    internal static string BinaryVersion => Release.GetProperty("binaryVersion").GetString()!;

    internal static string Digest(HelperTarget target)
    {
        string platform = target.Os + "-" + target.Architecture;
        foreach (var item in Release.GetProperty("artifacts").EnumerateArray())
            if (item.GetProperty("platform").GetString() == platform)
                return item.GetProperty("binarySha256").GetString()!;
        throw new HelperProtocolException("unsupported_platform");
    }

    private static JsonElement Load()
    {
        using var stream = typeof(HelperBundle).Assembly.GetManifestResourceStream("Wgslirp.Runtime.helper-release.json")
            ?? throw new InvalidOperationException("Missing helper release pins.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("protocolMin").GetInt32() != 1 || root.GetProperty("protocolMax").GetInt32() != 1)
            throw new InvalidOperationException("Helper manifest must match the implemented v1 protocol.");
        return root.Clone();
    }
}
