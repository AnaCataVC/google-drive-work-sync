using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GoogleDriveWorkSync.Helpers;

/// <summary>
/// Converts TimeSpan to/from a "hh:mm:ss" string for System.Text.Json.
/// System.Text.Json does not natively support TimeSpan roundtrip as a string;
/// this converter guarantees stable serialization across app versions and updates.
/// </summary>
public sealed class TimeSpanJsonConverter : JsonConverter<TimeSpan>
{
    public override TimeSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString();
            if (!string.IsNullOrWhiteSpace(raw) &&
                TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return TimeSpan.Zero;
    }

    public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options)
    {
        // Use invariant constant ("c") format ("hh:mm:ss" for < 24h) for readability and stable roundtrip.
        writer.WriteStringValue(value.ToString("c", CultureInfo.InvariantCulture));
    }
}
