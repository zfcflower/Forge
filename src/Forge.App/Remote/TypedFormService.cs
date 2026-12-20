using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Forge.App.Remote;

/// <summary>
/// Generic typed forms (#28): a form is a persisted schema of typed fields (string, number, integer, boolean, multiselect,
/// external) with optional <c>when</c> conditions and a validated reply. The service is pure JSON validation so both the
/// remote API and tests can exercise it without UI state.
/// </summary>
internal static class TypedForms
{
    public const string StatusPending = "pending";
    public const string StatusAnswered = "answered";
    public const string StatusCancelled = "cancelled";

    private static readonly string[] FieldTypes = ["string", "number", "integer", "boolean", "multiselect", "external"];

    public static bool TryValidateSchema(JsonElement fields, out string schemaJson, out string error)
    {
        schemaJson = string.Empty;
        error = string.Empty;
        if (fields.ValueKind != JsonValueKind.Array)
        {
            error = "'fields' must be an array.";
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var seen = 0;
        foreach (var field in fields.EnumerateArray())
        {
            seen++;
            if (field.ValueKind != JsonValueKind.Object)
            {
                error = "Every field must be an object.";
                return false;
            }

            if (!TryString(field, "id", out var id) || id.Length == 0 || id.Length > 128)
            {
                error = "Every field needs a non-empty 'id' of at most 128 characters.";
                return false;
            }

            if (!ids.Add(id))
            {
                error = $"Duplicate field id '{id}'.";
                return false;
            }

            if (!TryString(field, "type", out var type) || !FieldTypes.Contains(type, StringComparer.Ordinal))
            {
                error = $"Field '{id}' must have one of the types: {string.Join(", ", FieldTypes)}.";
                return false;
            }

            if (field.TryGetProperty("required", out var required)
                && required.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                error = $"Field '{id}' has a non-boolean 'required'.";
                return false;
            }

            if (type == "multiselect")
            {
                if (!field.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array || options.GetArrayLength() == 0)
                {
                    error = $"Multiselect field '{id}' needs a non-empty 'options' array.";
                    return false;
                }

                foreach (var option in options.EnumerateArray())
                {
                    if (option.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(option.GetString()))
                    {
                        error = $"Multiselect field '{id}' options must be non-empty strings.";
                        return false;
                    }
                }
            }
        }

        if (seen == 0)
        {
            error = "A form needs at least one field.";
            return false;
        }

        // Conditions may reference any field of the schema; validate after all ids are known.
        foreach (var field in fields.EnumerateArray())
        {
            var id = field.GetProperty("id").GetString()!;
            if (!field.TryGetProperty("when", out var when) || when.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (when.ValueKind != JsonValueKind.Object)
            {
                error = $"Field '{id}' has a non-object 'when' condition.";
                return false;
            }

            if (!TryString(when, "field", out var dependency) || !ids.Contains(dependency))
            {
                error = $"Field '{id}' condition references an unknown field.";
                return false;
            }

            if (dependency == id)
            {
                error = $"Field '{id}' cannot depend on itself.";
                return false;
            }

            var operators = 0;
            if (when.TryGetProperty("equals", out _))
            {
                operators++;
            }

            if (when.TryGetProperty("notEquals", out _))
            {
                operators++;
            }

            if (when.TryGetProperty("in", out var inValues))
            {
                if (inValues.ValueKind != JsonValueKind.Array)
                {
                    error = $"Field '{id}' condition 'in' must be an array.";
                    return false;
                }

                operators++;
            }

            if (when.TryGetProperty("contains", out var contains))
            {
                if (contains.ValueKind != JsonValueKind.String)
                {
                    error = $"Field '{id}' condition 'contains' must be a string.";
                    return false;
                }

                operators++;
            }

            if (operators != 1)
            {
                error = $"Field '{id}' condition must have exactly one operator (equals, notEquals, in, contains).";
                return false;
            }
        }

        schemaJson = fields.GetRawText();
        return true;
    }

    public static bool TryValidateValues(string schemaJson, JsonElement values, out string responseJson, out string error)
    {
        responseJson = string.Empty;
        error = string.Empty;
        if (values.ValueKind != JsonValueKind.Object)
        {
            error = "'values' must be an object.";
            return false;
        }

        using var schema = JsonDocument.Parse(schemaJson);
        var fields = schema.RootElement;
        var visibleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateArray())
        {
            var id = field.GetProperty("id").GetString()!;
            if (IsVisible(field, values))
            {
                visibleIds.Add(id);
            }
        }

        foreach (var property in values.EnumerateObject())
        {
            if (!visibleIds.Contains(property.Name))
            {
                // Fields outside the schema are refused; hidden conditional fields are ignored below (the client may send
                // a stale value after another field changed).
                var known = false;
                foreach (var field in fields.EnumerateArray())
                {
                    if (string.Equals(field.GetProperty("id").GetString(), property.Name, StringComparison.Ordinal))
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                {
                    error = $"Unknown field '{property.Name}'.";
                    return false;
                }
            }
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in fields.EnumerateArray())
            {
                var id = field.GetProperty("id").GetString()!;
                if (!IsVisible(field, values))
                {
                    continue;
                }

                var type = field.GetProperty("type").GetString()!;
                var required = field.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.True;
                var hasValue = values.TryGetProperty(id, out var value) && value.ValueKind is not JsonValueKind.Null;
                if (!hasValue)
                {
                    if (required)
                    {
                        error = $"Field '{id}' is required.";
                        return false;
                    }

                    writer.WriteNull(id);
                    continue;
                }

                switch (type)
                {
                    case "string":
                    case "external":
                        if (value.ValueKind != JsonValueKind.String)
                        {
                            error = $"Field '{id}' must be a string.";
                            return false;
                        }

                        if (required && string.IsNullOrEmpty(value.GetString()))
                        {
                            error = $"Field '{id}' is required.";
                            return false;
                        }

                        writer.WriteString(id, value.GetString());
                        break;
                    case "number":
                        if (value.ValueKind != JsonValueKind.Number)
                        {
                            error = $"Field '{id}' must be a number.";
                            return false;
                        }

                        writer.WriteNumber(id, value.GetDouble());
                        break;
                    case "integer":
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var integer))
                        {
                            error = $"Field '{id}' must be an integer.";
                            return false;
                        }

                        writer.WriteNumber(id, integer);
                        break;
                    case "boolean":
                        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            error = $"Field '{id}' must be a boolean.";
                            return false;
                        }

                        writer.WriteBoolean(id, value.GetBoolean());
                        break;
                    case "multiselect":
                        if (value.ValueKind != JsonValueKind.Array)
                        {
                            error = $"Field '{id}' must be an array of strings.";
                            return false;
                        }

                        var options = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var option in field.GetProperty("options").EnumerateArray())
                        {
                            options.Add(option.GetString()!);
                        }

                        var picks = new HashSet<string>(StringComparer.Ordinal);
                        writer.WriteStartArray(id);
                        foreach (var pick in value.EnumerateArray())
                        {
                            if (pick.ValueKind != JsonValueKind.String)
                            {
                                error = $"Field '{id}' picks must be strings.";
                                return false;
                            }

                            var label = pick.GetString()!;
                            if (!options.Contains(label))
                            {
                                error = $"Field '{id}' has unknown option '{label}'.";
                                return false;
                            }

                            if (!picks.Add(label))
                            {
                                error = $"Field '{id}' repeats option '{label}'.";
                                return false;
                            }

                            writer.WriteStringValue(label);
                        }

                        writer.WriteEndArray();
                        if (required && picks.Count == 0)
                        {
                            error = $"Field '{id}' is required.";
                            return false;
                        }

                        break;
                    default:
                        error = $"Field '{id}' has an unknown type.";
                        return false;
                }
            }

            writer.WriteEndObject();
        }

        responseJson = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        return true;
    }

    private static bool IsVisible(JsonElement field, JsonElement values)
    {
        if (!field.TryGetProperty("when", out var when) || when.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        var dependency = when.GetProperty("field").GetString()!;
        var present = values.TryGetProperty(dependency, out var value) && value.ValueKind is not JsonValueKind.Null;
        if (when.TryGetProperty("equals", out var expected))
        {
            return present && JsonEquals(value, expected);
        }

        if (when.TryGetProperty("notEquals", out var notExpected))
        {
            return !present || !JsonEquals(value, notExpected);
        }

        if (when.TryGetProperty("in", out var allowed))
        {
            if (!present)
            {
                return false;
            }

            foreach (var candidate in allowed.EnumerateArray())
            {
                if (JsonEquals(value, candidate))
                {
                    return true;
                }
            }

            return false;
        }

        if (when.TryGetProperty("contains", out var contains))
        {
            if (!present || value.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var wanted = contains.GetString();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), wanted, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.String && right.ValueKind == JsonValueKind.String)
        {
            return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
        }

        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            return left.GetDouble().Equals(right.GetDouble());
        }

        if (left.ValueKind is JsonValueKind.True or JsonValueKind.False && right.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return left.GetBoolean() == right.GetBoolean();
        }

        return false;
    }

    private static bool TryString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public static void WriteForm(Utf8JsonWriter writer, Forge.Abstractions.TypedFormRecord record)
    {
        writer.WriteStartObject();
        writer.WriteString("id", record.Id);
        if (record.SessionId is not null)
        {
            writer.WriteString("sessionID", record.SessionId);
        }

        writer.WriteString("title", record.Title);
        writer.WritePropertyName("fields");
        writer.WriteRawValue(record.SchemaJson, skipInputValidation: true);
        writer.WriteString("status", record.Status);
        if (record.ResponseJson is not null)
        {
            writer.WritePropertyName("values");
            writer.WriteRawValue(record.ResponseJson, skipInputValidation: true);
        }

        writer.WriteNumber("createdAt", record.CreatedAt.ToUnixTimeMilliseconds());
        writer.WriteNumber("updatedAt", record.UpdatedAt.ToUnixTimeMilliseconds());
        if (record.CancelledAt is { } cancelled)
        {
            writer.WriteNumber("cancelledAt", cancelled.ToUnixTimeMilliseconds());
        }

        writer.WriteEndObject();
    }
}
