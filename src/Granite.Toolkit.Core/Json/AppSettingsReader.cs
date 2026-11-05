using System.Text.Json;

namespace Granite.Toolkit.Core.Json;

/// <summary>
/// Read-only lookups in a Granite app's appsettings.json. Pure (bytes in,
/// value out), so the harness checks it. Values read here (connection
/// strings with passwords) are used in memory only, never logged or shown.
/// </summary>
public static class AppSettingsReader
{
    private static readonly JsonDocumentOptions Options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// ConnectionStrings:<paramref name="name"/>, matched ignoring case the
    /// way ASP.NET Core configuration does, or null when it's missing,
    /// empty or not a string.
    /// </summary>
    public static string? ConnectionString(byte[] file, string name)
    {
        ReadOnlySpan<byte> json = file;
        if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) json = json[3..];
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray(), Options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var section = Property(doc.RootElement, "ConnectionStrings");
            if (section is not { ValueKind: JsonValueKind.Object } s) return null;
            var value = Property(s, name);
            return value is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }
}
