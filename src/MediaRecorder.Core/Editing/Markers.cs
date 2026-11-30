using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaRecorder.Core.Editing;

/// <summary>Marker in der Zeitleiste: farbiges Fähnchen an einer Projektzeit.</summary>
public sealed record TimelineMarker(Guid Id, TimeSpan Time, int ColorIndex)
{
    /// <summary>Anzahl der Fähnchenfarben (die App bildet den Index auf ihre Palette ab).</summary>
    public const int ColorCount = 6;
}

/// <summary>
/// Marker der Schnittseite (Taste M). Bewusst getrennt vom Clip-Undo: Marker sind Notizen in der Zeit,
/// keine Schnittänderung. Beim Ausschneiden eines Bereichs (X) rücken sie wie die Clips nach.
/// </summary>
public sealed class MarkerList
{
    /// <summary>
    /// Zwei Marker näher als diese Spanne gelten als derselbe Ort (kein doppeltes Fähnchen). Kleiner als ein halbes Bild
    /// bei 60 fps, damit auch auf direkt benachbarten Bildern je ein Marker gesetzt werden kann.
    /// </summary>
    public static readonly TimeSpan SameSpotTolerance = TimeSpan.FromMilliseconds(5);

    private readonly List<TimelineMarker> _markers = new();
    private int _nextColor;

    public event EventHandler? Changed;

    /// <summary>Nach Zeit sortiert.</summary>
    public IReadOnlyList<TimelineMarker> All => _markers;

    public int Count => _markers.Count;

    public TimelineMarker? Find(Guid id) => _markers.FirstOrDefault(m => m.Id == id);

    /// <summary>Marker an (fast) genau dieser Zeit, sonst null.</summary>
    public TimelineMarker? At(TimeSpan time) =>
        _markers.FirstOrDefault(m => (m.Time - time).Duration() <= SameSpotTolerance);

    /// <summary>
    /// Setzt einen Marker; die Farbe wechselt reihum. Liegt dort schon einer, wird dieser zurückgegeben
    /// und <paramref name="added"/> ist false.
    /// </summary>
    public TimelineMarker Add(TimeSpan time, out bool added)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        if (At(time) is { } existing)
        {
            added = false;
            return existing;
        }
        var marker = new TimelineMarker(Guid.NewGuid(), time, _nextColor);
        _nextColor = (_nextColor + 1) % TimelineMarker.ColorCount;
        _markers.Add(marker);
        Sort();
        added = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return marker;
    }

    public bool Remove(Guid id)
    {
        if (_markers.RemoveAll(m => m.Id == id) == 0) return false;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool SetColor(Guid id, int colorIndex)
    {
        int i = _markers.FindIndex(m => m.Id == id);
        if (i < 0) return false;
        colorIndex = ((colorIndex % TimelineMarker.ColorCount) + TimelineMarker.ColorCount) % TimelineMarker.ColorCount;
        if (_markers[i].ColorIndex == colorIndex) return false;
        _markers[i] = _markers[i] with { ColorIndex = colorIndex };
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Nächster Marker strikt nach <paramref name="time"/>.</summary>
    public TimelineMarker? Next(TimeSpan time) => _markers.FirstOrDefault(m => m.Time > time + SameSpotTolerance);

    /// <summary>Letzter Marker strikt vor <paramref name="time"/>.</summary>
    public TimelineMarker? Previous(TimeSpan time) => _markers.LastOrDefault(m => m.Time < time - SameSpotTolerance);

    /// <summary>
    /// Passt die Marker an einen ausgeschnittenen Bereich an: Marker darin entfallen, spätere rücken um die Länge nach vorn.
    /// </summary>
    public void CutRange(TimeSpan start, TimeSpan end)
    {
        if (end <= start) return;
        var delta = end - start;
        bool changed = false;
        for (int i = _markers.Count - 1; i >= 0; i--)
        {
            var m = _markers[i];
            if (m.Time >= start && m.Time < end) { _markers.RemoveAt(i); changed = true; }
            else if (m.Time >= end) { _markers[i] = m with { Time = m.Time - delta }; changed = true; }
        }
        if (!changed) return;
        Sort();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        if (_markers.Count == 0) return;
        _markers.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Sort() => _markers.Sort((a, b) => a.Time.CompareTo(b.Time));
}
