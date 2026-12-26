using System.Text.RegularExpressions;

namespace Pim.Module.Mcp.Services;

/// <summary>
/// Exact GET routes that a scoped token may use as read dependencies. Native-note GET routes
/// belong to their matching read tools, while write tools may declare a narrowly scoped GET
/// preflight such as the current event read used to preserve omitted update fields.
/// </summary>
public static class McpReadEndpointMap
{
    private static readonly Dictionary<string, Regex[]> Map = Build();

    public static bool IsNativeNotePath(string path)
        => path.Equals("/api/v1/native-notes", StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith("/api/v1/native-notes/", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedForTool(string tool, string method, string path)
    {
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Map.TryGetValue(tool, out var patterns)) return false;
        var normalized = path.TrimEnd('/');
        return patterns.Any(pattern => pattern.IsMatch(normalized));
    }

    private static Dictionary<string, Regex[]> Build()
    {
        var map = new Dictionary<string, Regex[]>(StringComparer.Ordinal);
        Add(map, "get_native_notes", "/api/v1/native-notes/mcp/notes");
        Add(map, "get_native_note", "/api/v1/native-notes/mcp/tool/notes/{id}");
        Add(map, "get_native_note_versions", "/api/v1/native-notes/mcp/notes/{id}/versions");
        Add(map, "get_native_note_results", "/api/v1/native-notes/mcp/tool/notes/{id}/results");
        Add(map, "get_native_note_processing", "/api/v1/native-notes/mcp/tool/notes/{id}/processing");
        Add(map, "get_native_note_operation",
            "/api/v1/native-notes/mcp/notes/{id}/operations/{requestId}");
        Add(map, "get_native_note_package", "/api/v1/native-notes/mcp/notes/{id}/package");
        Add(map, "get_native_note_suggestions",
            "/api/v1/native-notes/mcp/tool/notes/{id}/suggestions");
        Add(map, "get_native_note_folders", "/api/v1/native-notes/mcp/folders");
        Add(map, "get_native_note_tags", "/api/v1/native-notes/mcp/tags");
        Add(map, "get_native_note_organization_recycle",
            "/api/v1/native-notes/mcp/organization-recycle");
        Add(map, "get_native_note_tag_rename_preview",
            "/api/v1/native-notes/mcp/tags/{tagId}/rename-preview");
        Add(map, "get_native_note_permanent_delete_preview",
            "/api/v1/native-notes/mcp/notes/{id}/permanent-delete-preview");

        // update_event reads the addressed event before a full PUT. Synthetic recurrence ids
        // use a one-instant events query so omitted fields come from the expanded occurrence.
        Add(map, "update_event", "/api/v1/calendar/events/{id}");
        Add(map, "update_event", "/api/v1/calendar/events");
        return map;
    }

    private static void Add(Dictionary<string, Regex[]> map, string tool, string pathTemplate)
    {
        // Regex.Escape only escapes the opening brace, so a replacement keyed on "\}" would
        // never match and every "{id}" route would stay a literal. Escape each literal segment
        // instead and treat whole brace segments as a single path parameter.
        var pattern = "^" + string.Join("/", pathTemplate.Split('/').Select(segment =>
            segment.StartsWith('{') && segment.EndsWith('}')
                ? "[^/]+"
                : Regex.Escape(segment))) + "$";
        var route = new Regex(
            pattern,
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        map[tool] = map.TryGetValue(tool, out var routes)
            ? [.. routes, route]
            : [route];
    }
}
