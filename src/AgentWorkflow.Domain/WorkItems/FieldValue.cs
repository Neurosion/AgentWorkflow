using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.WorkItems;

// One custom field's value. Text is the canonical rendering (invariant culture), so equality and queries are string compares.
public sealed record FieldValue(FieldType Type, string Text)
{
    public JsonNode ToJson() => Type switch
    {
        FieldType.Number => JsonValue.Create(decimal.Parse(Text, CultureInfo.InvariantCulture)),
        FieldType.Flag => JsonValue.Create(Text == "true"),
        _ => JsonValue.Create(Text),
    };

    // Coerces a JSON value to the declared type; strings are not silently turned into numbers or flags.
    public static Outcome<FieldValue> From(FieldDefinition field, JsonNode value)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(value);
        if (value is JsonValue v)
        {
            switch (field.Type, v.GetValueKind())
            {
                case (FieldType.Text, JsonValueKind.String):
                    return Outcome.Ok(new FieldValue(field.Type, v.GetValue<string>()));
                case (FieldType.Number, JsonValueKind.Number)
                    when decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
                    return Outcome.Ok(new FieldValue(field.Type, number.ToString(CultureInfo.InvariantCulture)));
                case (FieldType.Flag, JsonValueKind.True or JsonValueKind.False):
                    return Outcome.Ok(new FieldValue(field.Type, v.GetValueKind() == JsonValueKind.True ? "true" : "false"));
            }
        }

        return Outcome.Fail<FieldValue>(new Violation(
            ViolationCode.Rejected, $"{value.ToJsonString()} is not a valid {field.Type.ToString().ToLowerInvariant()} for field '{field.Name}'.", field.Name));
    }
}
