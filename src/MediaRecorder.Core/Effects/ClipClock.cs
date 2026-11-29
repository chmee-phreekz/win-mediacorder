namespace MediaRecorder.Core.Effects;

/// <summary>Worauf sich der Zeitstempel eines Frames im Effekt bezieht.</summary>
public enum ClipTimeBase
{
    /// <summary>Zeit in der Quelldatei (Clip beginnt bei SourceIn).</summary>
    Source,
    /// <summary>Zeit ab Clipanfang (Clip beginnt bei 0).</summary>
    Clip,
    /// <summary>Zeit in der Komposition (Clip beginnt bei seiner Timeline-Position).</summary>
    Composition,
}

/// <summary>
/// Rechnet den Zeitstempel eines Frames in eine Position innerhalb des Clips (0 … Cliplänge) um.
///
/// Hintergrund: Media Foundation dokumentiert nicht, worauf sich <c>RelativeTime</c> eines Frames bezieht, wenn ein
/// Effekt an einem Clip einer <c>MediaComposition</c> hängt (Quellzeit, Clipzeit oder Kompositionszeit). Die Uhr
/// erkennt das selbst: Sie prüft, welche Deutung einen Wert innerhalb des Clips ergibt. Ist das eindeutig, wird die
/// Deutung gemerkt. Der erste Frame einer neuen Effekt-Instanz liegt beim Export immer am Clipanfang, das löst die
/// meisten Mehrdeutigkeiten. Bei unbekanntem Zeitstempel wird ab dem letzten Frame weitergezählt.
/// Mit <see cref="Forced"/> lässt sich die Deutung festlegen, falls die Erkennung auf einem System danebenliegt.
/// </summary>
public sealed class ClipClock
{
    /// <summary>So nah muss der erste Frame am Clipanfang liegen, um als „Anfang“ zu gelten.</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromMilliseconds(120);
    /// <summary>Spielraum an den Clipgrenzen (Rundung, Frame-Raster).</summary>
    public static readonly TimeSpan EdgeTolerance = TimeSpan.FromMilliseconds(250);

    private static readonly ClipTimeBase[] Priority = [ClipTimeBase.Source, ClipTimeBase.Clip, ClipTimeBase.Composition];

    private readonly TimeSpan _sourceIn, _timelineStart, _duration;
    private bool _fresh = true;
    private TimeSpan _last;

    public ClipClock(TimeSpan sourceIn, TimeSpan timelineStart, TimeSpan duration, ClipTimeBase? forced = null)
    {
        _sourceIn = sourceIn;
        _timelineStart = timelineStart;
        _duration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
        Forced = forced;
    }

    public TimeSpan Duration => _duration;
    public ClipTimeBase? Forced { get; }
    /// <summary>Erkannte (gemerkte) Deutung, null solange unklar.</summary>
    public ClipTimeBase? Detected { get; private set; }

    /// <summary>Nach einem Sprung (Seek/Discard): der nächste Frame liegt nicht mehr sicher am Anfang.</summary>
    public void OnDiscontinuity() => _fresh = false;

    public TimeSpan Offset(ClipTimeBase b) => b switch
    {
        ClipTimeBase.Source => _sourceIn,
        ClipTimeBase.Clip => TimeSpan.Zero,
        _ => _timelineStart,
    };

    /// <summary>Position im Clip für einen Frame. <paramref name="frameTime"/> null = unbekannt.</summary>
    public TimeSpan Resolve(TimeSpan? frameTime, TimeSpan frameDuration)
    {
        bool fresh = _fresh;
        _fresh = false;
        TimeSpan pos;

        if (frameTime is not { } t)
        {
            pos = fresh ? TimeSpan.Zero : _last + frameDuration;
        }
        else if (Forced is { } f)
        {
            pos = t - Offset(f);
        }
        else if (Detected is { } d && InRange(t - Offset(d)))
        {
            pos = t - Offset(d);
        }
        else
        {
            Detected = null;
            pos = Detect(t, fresh) ?? _last + frameDuration;
        }

        _last = Clamp(pos);
        return _last;
    }

    private TimeSpan? Detect(TimeSpan t, bool fresh)
    {
        if (fresh)
        {
            // Erster Frame einer neuen Instanz: liegt er genau an einem der möglichen Anfänge, ist die Deutung klar.
            ClipTimeBase? best = null;
            var bestDist = StartTolerance;
            foreach (var b in Priority)
            {
                var dist = (t - Offset(b)).Duration();
                if (dist <= bestDist) { best = b; bestDist = dist; }
            }
            if (best is { } hit && Unambiguous(hit, t))
            {
                Detected = hit;
                return t - Offset(hit);
            }
        }

        var valid = Priority.Where(b => InRange(t - Offset(b))).ToList();
        if (valid.Count == 0) return null;
        // Gleiche Offsets ergeben dieselbe Position, das ist keine echte Mehrdeutigkeit.
        if (valid.Select(Offset).Distinct().Count() == 1) Detected = valid[0];
        return t - Offset(valid[0]);
    }

    /// <summary>Ein Treffer am Anfang ist nur eindeutig, wenn keine andere Deutung mit anderem Offset ebenfalls am Anfang läge.</summary>
    private bool Unambiguous(ClipTimeBase hit, TimeSpan t) =>
        !Priority.Any(b => Offset(b) != Offset(hit) && (t - Offset(b)).Duration() <= StartTolerance);

    private bool InRange(TimeSpan pos) => pos >= -EdgeTolerance && pos <= _duration + EdgeTolerance;

    private TimeSpan Clamp(TimeSpan pos) => pos < TimeSpan.Zero ? TimeSpan.Zero : pos > _duration ? _duration : pos;
}
