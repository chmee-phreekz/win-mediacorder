using System.Linq;
using System.Reflection;

namespace MediaRecorder.App.Services;

/// <summary>Versionsnummer aus Version.props (Repository-Wurzel), z.B. "Agora 1.50".</summary>
public static class AppVersion
{
    private static string? Get(string key) =>
        typeof(AppVersion).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value;

    public static string Letter => Get("MrVersionLetter") ?? "?";
    public static string Name => Get("MrVersionName") ?? "";
    public static string SubVersion => Get("MrSubVersion") ?? "";

    /// <summary>Ersteller aus Version.props (MrAuthor).</summary>
    public static string Author => Get("MrAuthor") is { Length: > 0 } a ? a : "–";

    /// <summary>Erstellungsdatum des Builds, z.B. "30.11.2026, 14:05".</summary>
    public static string BuildDate
    {
        get
        {
            var raw = Get("MrBuildDate");
            if (string.IsNullOrEmpty(raw)) return "–";
            return System.DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d)
                ? d.ToString("dd.MM.yyyy, HH:mm")
                : raw;
        }
    }

    /// <summary>Anzeige in der Titelleiste.</summary>
    public static string Display => $"{Name} {SubVersion}".Trim();
}
