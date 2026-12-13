using System.Text;
using System.Text.Json;

namespace Wgslirp.Protocol;

public sealed class HelperProtocolException(string code) : IOException(code)
{
    public string Code { get; } = code;
}

/// <summary>Reads bounded stdout frames from a single pipe reader.</summary>
public sealed class FrameReader(Stream input)
{
    public const int MaxPayloadBytes = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _payload = new byte[MaxPayloadBytes + 1];
    private readonly byte[] _chunk = new byte[4096];
    private int _offset;
    private int _available;

    public async Task<JsonElement?> ReadAsync(CancellationToken cancellationToken = default)
    {
        int size = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset == _available)
            {
                _available = await input.ReadAsync(_chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                _offset = 0;
                if (_available == 0)
                {
                    if (size == 0)
                    {
                        return null;
                    }

                    throw new HelperProtocolException(size > MaxPayloadBytes ? "frame_too_large" : "invalid_frame");
                }
            }

            byte value = _chunk[_offset++];
            if (value == (byte)'\n')
            {
                if (size > 0 && _payload[size - 1] == (byte)'\r')
                {
                    size--;
                }

                return ParsePayload(_payload.AsMemory(0, size));
            }

            if (size > MaxPayloadBytes || (size == MaxPayloadBytes && value != (byte)'\r'))
            {
                throw new HelperProtocolException("frame_too_large");
            }

            _payload[size++] = value;
        }
    }

    internal static JsonElement ParsePayload(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new HelperProtocolException("frame_too_large");
        }

        try
        {
            if (payload.Span.StartsWith("\uFEFF"u8))
            {
                throw new HelperProtocolException("invalid_frame");
            }

            _ = StrictUtf8.GetCharCount(payload.Span);
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new HelperProtocolException("invalid_frame");
            }

            ValidateTokens(json.RootElement);
            return json.RootElement.Clone();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            // System.Text.Json can include raw input in its exceptions.
            throw new HelperProtocolException("invalid_frame");
        }
    }

    private static void ValidateTokens(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new HelperProtocolException("invalid_frame");
                    }

                    ValidateTokens(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in value.EnumerateArray())
                {
                    ValidateTokens(item);
                }

                break;
            case JsonValueKind.String:
                // Force decoding so escaped, unpaired surrogates are rejected.
                _ = value.GetString();
                break;
            case JsonValueKind.Number:
                if (value.GetRawText().Any(digit => digit is < '0' or > '9'))
                {
                    throw new HelperProtocolException("invalid_frame");
                }

                break;
        }
    }
}
