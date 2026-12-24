using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace ProjectWarehouse.Server.Infrastructure;

internal static class ModelStateErrorMapper
{
    public static (ErrorCode Code, IReadOnlyDictionary<string, object>? Args) Resolve(ModelError error)
    {
        if (error.Exception is JsonException jex)
        {
            if (jex.Path is null)
                return (ErrorCode.InvalidJson, null);

            var msg = jex.Message.ToLowerInvariant();
            return msg.Contains("null") || msg.Contains("required")
                ? (ErrorCode.Required, null)
                : (ErrorCode.InvalidFormat, null);
        }

        if (Enum.TryParse<ErrorCode>(error.ErrorMessage, out var parsed))
            return (parsed, null);

        var annotation = error.ErrorMessage.ToLowerInvariant();
        if (annotation.Contains("required"))
            return (ErrorCode.Required, null);

        // ASP.NET Core catches JsonException for null → non-nullable value types and converts it
        // to an error message string without preserving the exception object. The message contains
        // "could not be converted" in both null and bad-format cases, but null for a typed field
        // is semantically "required but missing" — treat it as such.
        if (annotation.Contains("could not be converted"))
            return (ErrorCode.Required, null);

        if (annotation.Contains("maximum length") || annotation.Contains("too long"))
        {
            var max = ExtractNumber(annotation);
            var args = max.HasValue
                ? (IReadOnlyDictionary<string, object>)new Dictionary<string, object> { ["maximalLength"] = max.Value }
                : null;
            return (ErrorCode.TooLong, args);
        }

        if (annotation.Contains("minimum length") || annotation.Contains("too short"))
        {
            var min = ExtractNumber(annotation);
            var args = min.HasValue
                ? (IReadOnlyDictionary<string, object>)new Dictionary<string, object> { ["minimalLength"] = min.Value }
                : null;
            return (ErrorCode.TooShort, args);
        }

        if (annotation.Contains("invalid") || annotation.Contains("not valid"))
            return (ErrorCode.InvalidFormat, null);

        return (ErrorCode.ValidationError, null);
    }

    public static string NormalizeField(string key)
    {
        if (string.IsNullOrEmpty(key)) return "root";

        // Strip JSONPath root $ prefix generated for array-typed request bodies
        if (key.StartsWith("$."))
            key = key[2..];
        else if (key.StartsWith("$"))
            key = key[1..];

        if (key.Length == 0) return "root";
        return string.Join('.', key.Split('.').Select(part =>
            part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..]));
    }

    private static readonly Regex NumberInQuotes = new(@"'(\d+)'", RegexOptions.Compiled);

    private static int? ExtractNumber(string text)
    {
        var match = NumberInQuotes.Match(text);
        if (!match.Success) return null;
        return int.TryParse(match.Groups[1].Value, out var n) ? n : null;
    }
}
