using System.Globalization;
using System.Text.Json;

namespace Jarvis.Shell;

public sealed record PresentedResult(IReadOnlyList<FileResultItem> Files, string? ScreenshotPath)
{
    public static readonly PresentedResult Empty = new([], null);
}

/// <summary>
/// Turns a tool result into something worth showing: file cards and a screenshot. Only fields the owner would want are read; the
/// opaque result ids and everything else in the payload are ignored, so nothing internal can reach the screen.
/// </summary>
public static class ResultPresenter
{
    public const int MaxFiles = 12;

    public static PresentedResult Present(string tool, string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return PresentedResult.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
            {
                return PresentedResult.Empty;
            }

            switch (tool)
            {
                case "fs_list":
                    return new PresentedResult(Files(root, "entries"), null);
                case "fs_search":
                    return new PresentedResult(Files(root, "results"), null);
                case "storage_report":
                    return new PresentedResult(Files(root, "largest"), null);
                case "take_screenshot":
                    return root.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String && path.GetString() is { Length: > 0 } file
                        ? new PresentedResult([], file)
                        : PresentedResult.Empty;
                default:
                    return PresentedResult.Empty;
            }
        }
        catch (JsonException)
        {
            return PresentedResult.Empty;
        }
    }

    private static List<FileResultItem> Files(JsonElement root, string property)
    {
        var items = new List<FileResultItem>();
        if (!root.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var entry in array.EnumerateArray())
        {
            if (items.Count >= MaxFiles)
            {
                break;
            }

            var name = Text(entry, "name");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var location = Text(entry, "location");
            var folder = entry.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.True
                         || (entry.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Number)
                         || Text(entry, "kind") == "folder";
            items.Add(new FileResultItem(
                name,
                location,
                string.IsNullOrEmpty(location) ? name : Path.Combine(location, name),
                Text(entry, "size"),
                Text(entry, "modified"),
                folder ? "folder" : Text(entry, "kind"),
                folder));
        }

        return items;
    }

    private static string Text(JsonElement entry, string property) =>
        entry.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty,
            }
            : string.Empty;

    /// <summary>"12.4 MB" style text from a stored number, for sources that give raw bytes.</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
