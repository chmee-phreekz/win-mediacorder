namespace MediaRecorder.Core.Editing;

/// <summary>
/// Bild-Schnellzugriff im Schnitt: die ersten Bilder eines Ordners, die als Kacheln über dem Medienpool liegen.
/// Regel: nur die oberste Ebene, nur bekannte Bildendungen, keine versteckten/Systemdateien,
/// sortiert wie im Explorer (Zahlen nach Wert: „Bild2“ vor „Bild10“).
/// </summary>
public static class QuickImages
{
    /// <summary>Anzahl der Kacheln.</summary>
    public const int SlotCount = 3;

    /// <summary>Wählt aus Dateinamen/Pfaden die ersten <paramref name="count"/> Bilder.</summary>
    public static IReadOnlyList<string> Select(IEnumerable<string> paths, IEnumerable<string> imageExtensions, int count = SlotCount)
    {
        var ext = new HashSet<string>(imageExtensions, StringComparer.OrdinalIgnoreCase);
        return paths
            .Where(p => ext.Contains(Path.GetExtension(p)))
            .OrderBy(p => Path.GetFileName(p), NaturalComparer.Instance)
            .Take(Math.Max(0, count))
            .ToList();
    }

    /// <summary>Liest den Ordner und wählt die Bilder. Fehlender oder unlesbarer Ordner = leere Liste.</summary>
    public static IReadOnlyList<string> FromFolder(string? folder, IEnumerable<string> imageExtensions, int count = SlotCount)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];
        try
        {
            var files = new DirectoryInfo(folder)
                .EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
                .Select(f => f.FullName);
            return Select(files, imageExtensions, count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Natürliche Sortierung ohne Groß-/Kleinschreibung: Ziffernfolgen werden als Zahl verglichen.</summary>
    public sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    int si = i, sj = j;
                    while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                    while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                    var a = x[si..i].TrimStart('0');
                    var b = y[sj..j].TrimStart('0');
                    int c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
                    if (c != 0) return c;
                }
                else
                {
                    int c = string.Compare(x, i, y, j, 1, StringComparison.OrdinalIgnoreCase);
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            int rest = (x.Length - i).CompareTo(y.Length - j);
            return rest != 0 ? rest : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
    }
}
