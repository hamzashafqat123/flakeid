using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlakeId.Core;

/// <summary>
/// Writes an ID as a JSON string and reads only strings. JavaScript rounds numbers above 2^53, so an ID that
/// arrives as a JSON number may already be a different one.
/// </summary>
public sealed class FlakeJsonConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && TryParse(reader.GetString(), out var id)
            ? id
            : throw new JsonException("An ID must be a string of digits.");

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));

    public static bool TryParse(string? text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);
}
