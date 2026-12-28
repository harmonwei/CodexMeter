using System.Text.Json;

namespace CodexMeter.Core;

internal enum Source { Main, Agent, Review, Unknown, Excluded }

internal readonly record struct Usage(long Ticks, Source Source, long Input, long Cached, long Output, long Tokens);

internal sealed class RolloutReader
{
    private readonly byte[] block = new byte[64 * 1024];
    private readonly byte[] line = new byte[128 * 1024];

    // Only a complete line advances the checkpoint. Codex may append the rest after this scan.
    public long Read(Stream stream, long? end, ref Source source, ref bool malformed,
        Action<string, bool, Usage> add)
    {
        // Sealed Zstandard archives are read to EOF; only plain logs have byte checkpoints.
        long offset = end.HasValue ? stream.Position : 0;
        long checkpoint = offset;
        int used = 0;
        bool oversized = false;
        while (!end.HasValue || offset < end.Value)
        {
            int count = stream.Read(block, 0, (int)Math.Min(block.Length, (end ?? long.MaxValue) - offset));
            if (count == 0 && !end.HasValue) break;
            if (count == 0) throw new EndOfStreamException();
            offset += count;
            var remaining = block.AsSpan(0, count);
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf((byte)'\n');
                int length = newline < 0 ? remaining.Length : newline;
                int copy = Math.Min(line.Length - used, length);
                remaining[..copy].CopyTo(line.AsSpan(used));
                used += copy;
                oversized |= copy != length;
                if (newline < 0) break;

                var bytes = line.AsMemory(0, used);
                if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                try
                {
                    Parse(bytes, oversized, ref source, add);
                }
                catch (JsonException)
                {
                    malformed = true;
                }
                if (source == Source.Excluded) return end ?? offset;
                remaining = remaining[(length + 1)..];
                checkpoint = offset - remaining.Length;
                used = 0;
                oversized = false;
            }
        }
        return checkpoint;
    }

    private static void Parse(ReadOnlyMemory<byte> bytes, bool oversized, ref Source source,
        Action<string, bool, Usage> add)
    {
        // Skip conversation bodies, tool results, cumulative token_count snapshots and replayed metadata.
        var head = bytes.Span[..Math.Min(bytes.Length, 384)];
        if (!(source == Source.Unknown && head.IndexOf("\"session_meta\""u8) >= 0) &&
            head.IndexOf("\"token_usage_record\""u8) < 0 && head.IndexOf("\"raw_response_completed\""u8) < 0)
            return;

        if (oversized) throw new JsonException();
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var type = Text(root, "type");
        var payload = Field(root, "payload");
        if (type == "session_meta" && source == Source.Unknown)
        {
            // A fork may contain another session_meta copied from the parent.
            if (Text(payload, "originator") != "Codex Desktop")
                source = Source.Excluded;
            else
                source = Text(payload, "thread_source") switch
                {
                    "guardian_review" => Source.Review,
                    "subagent" => Source.Agent,
                    "user" or "voice_chat" => Source.Main,
                    _ => throw new JsonException()
                };
            return;
        }

        bool forwarded = type == "event_msg" && Text(payload, "type") == "raw_response_completed" &&
            Field(payload, "guardian").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False);
        if (!forwarded && type != "token_usage_record") return;
        var usage = Field(payload, forwarded ? "token_usage" : "usage");
        string? id = Text(payload, "response_id");
        var timestamp = Field(root, "timestamp");
        if (source == Source.Unknown || string.IsNullOrWhiteSpace(id) ||
            timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var time))
            throw new JsonException();

        var input = Number(usage, "input_tokens");
        var cached = Number(usage, "cached_input_tokens", optional: true);
        if (cached > input) throw new JsonException();
        add(id, forwarded, new Usage(time.UtcTicks, forwarded ? Source.Review : source, input, cached,
            Number(usage, "output_tokens"), Number(usage, "total_tokens")));
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long Number(JsonElement obj, string key, bool optional = false)
    {
        var value = Field(obj, key);
        if (optional && value.ValueKind == JsonValueKind.Undefined) return 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long count) || count < 0)
            throw new JsonException();
        return count;
    }
}
