namespace MediaRecorder.Core.Editing;

/// <summary>
/// Ein Abschnitt einer Quelle auf einer Spur. Unveränderlich: jede Bearbeitung erzeugt einen neuen Datensatz,
/// dadurch sind Undo/Redo-Schnappschüsse billig und sicher.
/// </summary>
public sealed record TimelineClip
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid AssetId { get; init; }
    /// <summary>0 = V1 (Hauptspur), 1 = V2 (Overlay, liegt im Bild über V1), 2 = A1 (nur Audio).</summary>
    public required int Track { get; init; }
    /// <summary>Position auf der Timeline.</summary>
    public required TimeSpan Start { get; init; }
    /// <summary>Startpunkt innerhalb der Quelle.</summary>
    public required TimeSpan SourceIn { get; init; }
    /// <summary>Endpunkt innerhalb der Quelle (exklusiv).</summary>
    public required TimeSpan SourceOut { get; init; }
    public bool AudioMuted { get; init; }
    /// <summary>Effekte am Clip (jede Art höchstens einmal). Die Liste wird nie verändert, nur ersetzt.</summary>
    public IReadOnlyList<ClipEffect> Effects { get; init; } = [];

    public TimeSpan Duration => SourceOut - SourceIn;
    public TimeSpan End => Start + Duration;

    public bool Contains(TimeSpan t) => t >= Start && t < End;
    public bool Overlaps(TimeSpan start, TimeSpan end) => start < End && end > Start;

    /// <summary>Quellzeit, die an Timeline-Zeit <paramref name="t"/> zu sehen ist.</summary>
    public TimeSpan ToSourceTime(TimeSpan t) => SourceIn + (t - Start);

    public ClipEffect? GetEffect(ClipEffectKind kind) => Effects.FirstOrDefault(e => e.Kind == kind);
    public bool HasEffect(ClipEffectKind kind) => Effects.Any(e => e.Kind == kind);

    /// <summary>Kopie mit gesetztem (bzw. ersetztem) Effekt.</summary>
    public TimelineClip WithEffect(ClipEffect effect) =>
        this with { Effects = Effects.Where(e => e.Kind != effect.Kind).Append(effect).OrderBy(e => e.Kind).ToArray() };

    public TimelineClip WithoutEffect(ClipEffectKind kind) =>
        HasEffect(kind) ? this with { Effects = Effects.Where(e => e.Kind != kind).ToArray() } : this;

    /// <summary>Linker Teil nach einem Schnitt: Effekte am Clipende entfallen.</summary>
    internal TimelineClip WithoutTailEffects() =>
        Effects.Any(e => ClipEffects.IsTail(e.Kind)) ? this with { Effects = Effects.Where(e => !ClipEffects.IsTail(e.Kind)).ToArray() } : this;

    /// <summary>Rechter Teil nach einem Schnitt: Effekte am Clipanfang entfallen.</summary>
    internal TimelineClip WithoutHeadEffects() =>
        Effects.Any(e => ClipEffects.IsHead(e.Kind)) ? this with { Effects = Effects.Where(e => !ClipEffects.IsHead(e.Kind)).ToArray() } : this;
}
