using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MediaRecorder.Core.Editing;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Graphics.Imaging;

namespace MediaRecorder.App.Services.Editing;

/// <summary>
/// Hält den MediaPlayer der Vorschau und erzeugt nach Timeline-Änderungen einen neuen Vorschau-Stream
/// (MediaComposition.GeneratePreviewMediaStreamSource). Position und Wiedergabezustand bleiben dabei erhalten.
///
/// Scrubben (seit Agora 1.56):
/// - Im Stillstand wird der Vorschau-Player beim Scrubben gar nicht bewegt. Stattdessen rendert die Komposition
///   das Einzelbild an der Abspielposition (MediaComposition.GetThumbnailAsync, bildgenau). Der Stream der
///   Komposition verkraftet viele schnelle Sprünge schlecht: Bilder blieben schwarz und H.264-Dateien liefen
///   in Dekodierfehler. Erst beim Start der Wiedergabe springt der Player einmal an die Abspielposition.
/// - Es läuft immer höchstens ein Einzelbild-Auftrag und höchstens ein Player-Sprung. Weitere Anfragen
///   ersetzen die wartende; nach Abschluss wird nur die jeweils letzte Position bearbeitet.
/// </summary>
public sealed class PreviewController : IDisposable
{
    private static readonly TimeSpan SeekTimeout = TimeSpan.FromSeconds(1);

    private readonly CompositionBuilder _builder = new();
    private readonly object _seekLock = new();
    private readonly List<MediaSource> _retired = new();
    private int _generation;
    private TimeSpan? _pendingSeek;
    private bool _resumeAfterOpen;
    private bool _opened;

    // Player-Sprünge zusammenfassen
    private bool _seekInFlight;
    private DateTime _seekStartedUtc;
    private TimeSpan? _queuedSeek;

    // Einzelbilder zusammenfassen
    private MediaComposition? _composition;
    private TimeSpan _compositionDuration;
    private int _width, _height;
    private TimeSpan? _frameRequest;
    private bool _frameLoopRunning;

    public PreviewController()
    {
        Player = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false };
        Player.MediaOpened += OnMediaOpened;
        Player.MediaFailed += OnMediaFailed;
        Player.PlaybackSession.SeekCompleted += OnSeekCompleted;
    }

    public MediaPlayer Player { get; }

    /// <summary>Fehler beim Öffnen des Vorschau-Streams (Aufruf auf einem Hintergrund-Thread).</summary>
    public event EventHandler<string>? PreviewFailed;

    /// <summary>Der Vorschau-Stream ist geöffnet (Aufruf auf einem Hintergrund-Thread).</summary>
    public event EventHandler? Opened;

    /// <summary>
    /// Ein Einzelbild für die Stillstandsanzeige ist fertig (Aufruf auf dem Thread, der <see cref="RequestFrame"/>
    /// aufgerufen hat). Der Empfänger übernimmt den Stream und muss ihn freigeben.
    /// </summary>
    public event EventHandler<PreviewStill>? FrameRendered;

    /// <summary>Ein Einzelbild konnte nicht erzeugt werden; die Anzeige sollte auf den Player zurückfallen.</summary>
    public event EventHandler<TimeSpan>? FrameFailed;

    public bool IsPlaying => Player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    public TimeSpan Position => Player.PlaybackSession.Position;

    public CompositionBuilder Builder => _builder;

    /// <summary>Baut die Vorschau neu. Ältere, noch laufende Aufrufe werden verworfen.</summary>
    public async Task RefreshAsync(Timeline timeline, int width, int height, TimeSpan position)
    {
        int generation = ++_generation;
        bool wasPlaying = IsPlaying;

        if (timeline.IsEmpty)
        {
            _composition = null;
            SwapSource(null);
            return;
        }

        var composition = await _builder.BuildAsync(timeline, width, height);
        if (generation != _generation) return; // inzwischen gab es eine neuere Änderung

        _composition = composition;
        _compositionDuration = timeline.Duration;
        _width = width;
        _height = height;

        var stream = composition.GeneratePreviewMediaStreamSource(width, height);
        _pendingSeek = position < timeline.Duration ? position : timeline.Duration;
        _resumeAfterOpen = wasPlaying;
        SwapSource(MediaSource.CreateFromMediaStreamSource(stream));
    }

    /// <summary>Startet die Wiedergabe ab <paramref name="from"/>, falls der Player nicht schon dort steht.</summary>
    public void Play(TimeSpan from)
    {
        if (Player.Source is null) return;
        if (!_opened)
        {
            // Stream öffnet noch: Position und Start übernimmt OnMediaOpened.
            _pendingSeek = from;
            _resumeAfterOpen = true;
            return;
        }
        if ((Player.PlaybackSession.Position - from).Duration() > TimeSpan.FromMilliseconds(20))
            Seek(from);
        Player.Play();
    }

    public void Pause()
    {
        _resumeAfterOpen = false;
        Player.Pause();
    }

    /// <summary>Bewegt den Player. Schnell aufeinanderfolgende Sprünge werden zusammengefasst.</summary>
    public void Seek(TimeSpan position)
    {
        if (Player.Source is null) return;
        if (!_opened)
        {
            _pendingSeek = position;
            return;
        }
        lock (_seekLock)
        {
            // Ein Sprung läuft noch: nur die letzte Zielposition merken. Kommt SeekCompleted nicht
            // (z. B. weil die Quelle gewechselt wurde), gilt der Sprung nach SeekTimeout als erledigt.
            if (_seekInFlight && DateTime.UtcNow - _seekStartedUtc < SeekTimeout)
            {
                _queuedSeek = position;
                return;
            }
            _seekInFlight = true;
            _seekStartedUtc = DateTime.UtcNow;
            _queuedSeek = null;
        }
        Player.PlaybackSession.Position = position;
    }

    /// <summary>
    /// Fordert das Einzelbild an <paramref name="position"/> an (für Stillstand und Scrubben).
    /// Muss vom UI-Thread aufgerufen werden; das Ergebnis kommt über <see cref="FrameRendered"/>.
    /// </summary>
    public void RequestFrame(TimeSpan position)
    {
        if (_composition is null) return;
        _frameRequest = position;
        if (!_frameLoopRunning) _ = RunFrameLoopAsync();
    }

    private async Task RunFrameLoopAsync()
    {
        _frameLoopRunning = true;
        try
        {
            while (_frameRequest is { } t && _composition is { } composition)
            {
                _frameRequest = null;
                int generation = _generation;

                // Das letzte Bild liegt eine Bilddauer vor dem Ende; genau am Ende gibt es kein Bild mehr.
                var last = _compositionDuration - TimeSpan.FromMilliseconds(40);
                if (t > last) t = last;
                if (t < TimeSpan.Zero) t = TimeSpan.Zero;

                ImageStream? image = null;
                try
                {
                    image = await composition.GetThumbnailAsync(t, _width, _height, VideoFramePrecision.NearestFrame);
                }
                catch (Exception)
                {
                    image = null;
                }

                if (generation != _generation)
                {
                    // Timeline wurde inzwischen geändert; das Bild ist veraltet.
                    image?.Dispose();
                    continue;
                }
                if (image is null) FrameFailed?.Invoke(this, t);
                else FrameRendered?.Invoke(this, new PreviewStill(t, image));
            }
        }
        finally
        {
            _frameLoopRunning = false;
        }
    }

    private void OnSeekCompleted(MediaPlaybackSession session, object args)
    {
        TimeSpan next;
        lock (_seekLock)
        {
            if (_queuedSeek is not { } q)
            {
                _seekInFlight = false;
                return;
            }
            next = q;
            _queuedSeek = null;
            _seekStartedUtc = DateTime.UtcNow;
        }
        session.Position = next;
    }

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        _opened = true;
        lock (_seekLock)
        {
            _seekInFlight = false;
            _queuedSeek = null;
        }
        if (_pendingSeek is { } seek)
            sender.PlaybackSession.Position = seek;
        _pendingSeek = null;
        if (_resumeAfterOpen) sender.Play();
        _resumeAfterOpen = false;

        // Die alte Quelle erst freigeben, wenn die neue läuft; vorher kann der Player noch Bilder daraus lesen.
        DisposeRetired(keep: sender.Source as MediaSource);
        Opened?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _opened = false;
        lock (_seekLock)
        {
            _seekInFlight = false;
            _queuedSeek = null;
        }
    }

    private void SwapSource(MediaSource? source)
    {
        var old = Player.Source as MediaSource;
        _opened = false;
        lock (_seekLock)
        {
            _seekInFlight = false;
            _queuedSeek = null;
        }
        try
        {
            Player.Source = source;
        }
        catch (Exception ex)
        {
            PreviewFailed?.Invoke(this, ex.Message);
        }
        if (old is not null)
        {
            lock (_retired) _retired.Add(old);
        }
        if (source is null) DisposeRetired(keep: null);
    }

    private void DisposeRetired(MediaSource? keep)
    {
        List<MediaSource> toDispose;
        lock (_retired)
        {
            toDispose = _retired.FindAll(s => !ReferenceEquals(s, keep));
            _retired.RemoveAll(s => !ReferenceEquals(s, keep));
        }
        foreach (var s in toDispose)
        {
            try { s.Dispose(); } catch (Exception) { /* bereits freigegeben */ }
        }
    }

    public void Dispose()
    {
        _generation++;
        _composition = null;
        Player.MediaOpened -= OnMediaOpened;
        Player.MediaFailed -= OnMediaFailed;
        Player.PlaybackSession.SeekCompleted -= OnSeekCompleted;
        SwapSource(null);
        Player.Dispose();
    }
}

/// <summary>Gerendertes Einzelbild der Vorschau. Der Empfänger gibt <see cref="Image"/> frei.</summary>
public sealed record PreviewStill(TimeSpan Position, ImageStream Image);
