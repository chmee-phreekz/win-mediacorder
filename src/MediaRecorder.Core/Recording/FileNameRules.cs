using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MediaRecorder.Core.Recording;

/// <summary>
/// Regeln für Windows-Dateinamen. Bewusst fest eingebaut statt Path.GetInvalidFileNameChars():
/// Das liefert je nach Betriebssystem andere Zeichen (unter Linux nur '/' und '\0'), die Aufnahme landet aber immer
/// auf einem Windows-Dateisystem.
/// </summary>
public static class FileNameRules
{
    /// <summary>Länge, auf die ein Projektname gekürzt wird (Pfade bleiben so deutlich unter 260 Zeichen).</summary>
    public const int MaxProjectNameLength = 80;

    /// <summary>In Windows-Dateinamen verbotene sichtbare Zeichen (dazu kommen alle Steuerzeichen 0–31).</summary>
    public const string InvalidVisibleChars = "<>:\"/\\|?*";

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static bool IsInvalidChar(char c) => c < 32 || c == 127 || InvalidVisibleChars.IndexOf(c) >= 0;

    /// <summary>Die verbotenen Zeichen im Text, jedes nur einmal, in der Reihenfolge des Auftretens.</summary>
    public static IReadOnlyList<char> FindInvalidChars(string? text) =>
        string.IsNullOrEmpty(text) ? Array.Empty<char>() : text.Where(IsInvalidChar).Distinct().ToArray();

    /// <summary>
    /// Entfernt nur verbotene Zeichen. Für die Eingabe während des Tippens: Leerzeichen und Punkte am Ende bleiben
    /// stehen, sonst könnte man kein Wort nach einem Leerzeichen anfangen.
    /// </summary>
    public static string RemoveInvalidChars(string? text) =>
        string.IsNullOrEmpty(text) ? "" : new string(text.Where(c => !IsInvalidChar(c)).ToArray());

    /// <summary>
    /// True, wenn der Name (vor dem ersten Punkt, ohne Leerzeichen am Ende) ein reservierter Gerätename ist,
    /// z. B. „CON“, „nul.txt“, „COM1 “.
    /// </summary>
    public static bool IsReservedName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return Reserved.Contains(stem);
    }

    /// <summary>
    /// Macht aus beliebigem Text einen gültigen Windows-Dateinamen (ohne Endung): verbotene Zeichen werden zu '_',
    /// Leerzeichen am Anfang sowie Leerzeichen und Punkte am Ende fallen weg, reservierte Namen bekommen ein '_'
    /// vorangestellt. Leere Eingabe ergibt "".
    /// </summary>
    public static string Sanitize(string? text, int maxLength = int.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            sb.Append(IsInvalidChar(c) ? '_' : c);

        var name = sb.ToString().Trim(' ');
        if (name.Length > maxLength) name = name[..maxLength];
        name = name.TrimEnd(' ', '.');
        if (name.Length == 0) return "";

        if (IsReservedName(name)) name = "_" + name;
        return name;
    }

    /// <summary>Projektname so, wie er im Dateinamen landet ("" = kein Projektname).</summary>
    public static string SanitizeProjectName(string? projectName) => Sanitize(projectName, MaxProjectNameLength);

    /// <summary>
    /// Hinweis für die Oberfläche, wenn der Projektname nicht unverändert in den Dateinamen übernommen werden kann.
    /// Null = alles in Ordnung.
    /// </summary>
    public static string? DescribeProjectNameChange(string? projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName)) return null;

        var invalid = FindInvalidChars(projectName);
        if (invalid.Count > 0)
            return $"Nicht erlaubt im Dateinamen: {FormatChars(invalid)}";

        var clean = SanitizeProjectName(projectName);
        var trimmed = projectName.Trim(' ');
        if (clean == trimmed) return null;

        if (clean.Length == 0)
            return "Der Name besteht nur aus Punkten und wird nicht verwendet.";
        if (IsReservedName(trimmed.TrimEnd('.')) || IsReservedName(trimmed))
            return $"„{trimmed}“ ist unter Windows ein reservierter Name. Gespeichert wird als „{clean}“.";
        if (trimmed.Length > MaxProjectNameLength)
            return $"Der Name wird auf {MaxProjectNameLength} Zeichen gekürzt: „{clean}“.";
        return $"Punkte am Ende sind im Dateinamen nicht erlaubt. Gespeichert wird als „{clean}“.";
    }

    /// <summary>Zeichen lesbar auflisten, Steuerzeichen als „Steuerzeichen“.</summary>
    public static string FormatChars(IEnumerable<char> chars)
    {
        var parts = new List<string>();
        bool control = false;
        foreach (var c in chars)
        {
            if (c < 32 || c == 127) control = true;
            else parts.Add(c.ToString());
        }
        if (control) parts.Add("Steuerzeichen");
        return string.Join(" ", parts);
    }
}
