using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaRecorder.App.Services.Editing;
using MediaRecorder.Core.Editing;
using MediaRecorder.Core.Effects;
using MediaRecorder.Core.Encoding;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace MediaRecorder.App.ViewModels;

/// <summary>Ausgabeformat des Projekts: bestimmt Seitenverhältnis von Vorschau und Export.</summary>
public sealed record ProjectFormat(string Name, int Width, int Height, double FrameRate)
{
    public double AspectRatio => Width / (double)Height;
    public override string ToString() => Name;

    public static IReadOnlyList<ProjectFormat> All { get; } =
    [
        new("1080p 16:9 · 30 fps", 1920, 1080, 30),
        new("1080p 16:9 · 25 fps", 1920, 1080, 25),
        new("1080p 16:9 · 60 fps", 1920, 1080, 60),
        new("720p 16:9 · 30 fps", 1280, 720, 30),
        new("2160p 16:9 · 30 fps", 3840, 2160, 30),
        new("Hochkant 9:16 · 30 fps", 1080, 1920, 30),
        new("Quadrat 1:1 · 30 fps", 1080, 1080, 30),
        new("4:3 · 30 fps", 1440, 1080, 30),
    ];

    /// <summary>Passendes Format zur ersten Videoquelle (Seitenverhältnis und Bildrate).</summary>
    public static ProjectFormat SuggestFor(MediaAsset asset)
    {
        double ar = asset.AspectRatio;
        var candidates = All.OrderBy(f => Math.Abs(f.AspectRatio - ar))
            .ThenBy(f => Math.Abs(f.FrameRate - (asset.FrameRate > 0 ? asset.FrameRate : 30)))
            .ThenBy(f => Math.Abs(f.Height - Math.Min(asset.Height, asset.Width)));
        return candidates.First();
    }
}

/// <summary>Eintrag im Medienpool.</summary>
public sealed partial class MediaAssetItem : ObservableObject
{
    public MediaAssetItem(MediaAsset asset) => Asset = asset;

    public MediaAsset Asset { get; }
    public string Name => Asset.DisplayName;
    public string Glyph => Asset.Kind switch { MediaKind.Audio => "", MediaKind.Image => "", _ => "" };

    public string Info => Asset.Kind switch
    {
        MediaKind.Audio => $"Audio · {Timecode.Format(Asset.Duration, 0)[..8]}",
        MediaKind.Image => $"Bild · {Asset.Width}×{Asset.Height}",
        _ => $"{Asset.Width}×{Asset.Height} · {Asset.FrameRate:0.##} fps · {Timecode.Format(Asset.Duration, 0)[..8]}{(Asset.HasAudio ? "" : " · ohne Ton")}",
    };

    [ObservableProperty] public partial BitmapImage? Thumbnail { get; set; }
}

public sealed partial class EditViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly MediaImportService _import = new();
    private readonly PreviewController _preview = new();
    private readonly ExportService _export = new();
    private readonly WaveformService _waveforms = new();
    private readonly DispatcherQueueTimer _refreshTimer;
    private readonly DispatcherQueueTimer _positionTimer;
    private CancellationTokenSource? _exportCts;
    private bool _formatChosenByUser;
    private bool _previewRetried;
    private int _frameSeq;

    public EditViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Timeline.Changed += (_, _) => OnTimelineChanged();

        // Vorschau nicht bei jedem Mausschritt neu bauen, sondern kurz nach der letzten Änderung.
        _refreshTimer = dispatcher.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(250);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick += async (_, _) => await RefreshPreviewAsync();

        _positionTimer = dispatcher.CreateTimer();
        _positionTimer.Interval = TimeSpan.FromMilliseconds(33);
        _positionTimer.Tick += (_, _) => OnPositionTick();

        _preview.Player.PlaybackSession.PlaybackStateChanged += (s, _) =>
            _dispatcher.TryEnqueue(() => OnPlaybackStateChanged(s.PlaybackState));
        _preview.Player.MediaFailed += (_, e) =>
            _dispatcher.TryEnqueue(() => OnPreviewFailed(e.ErrorMessage));
        _preview.PreviewFailed += (_, msg) =>
            _dispatcher.TryEnqueue(() => ErrorMessage = $"Vorschau-Fehler: {msg}");
        _preview.Opened += (_, _) => _dispatcher.TryEnqueue(() => _previewRetried = false);
        _preview.FrameRendered += async (_, f) => await ShowFrameAsync(f);
        _preview.FrameFailed += (_, t) =>
        {
            // Einzelbild ging nicht: auf den Player zurückfallen, der dann selbst springt.
            ScrubFrame = null;
            _preview.Seek(t);
        };

        _waveforms.WaveformReady += (_, id) => _dispatcher.TryEnqueue(() =>
        {
            WaveformsChanged?.Invoke(this, EventArgs.Empty);
            // Normalisierung wartet auf den Pegel aus der Wellenform.
            if (Timeline.AllClips.Any(c => c.AssetId == id && EffectPlanner.NeedsPeak(c)))
                SchedulePreviewRefresh();
        });
        _preview.Builder.PeakProvider = PeakFor;

        _loading = true;
        Format = ProjectFormat.All[0]; // Vorgabe, nicht vom Benutzer gewählt
        _loading = false;
    }

    /// <summary>True, solange der Konstruktor Vorgaben setzt: OnFormatChanged reagiert dann nicht.</summary>
    private bool _loading;

    public Timeline Timeline { get; } = new();
    /// <summary>Marker-Fähnchen in der Zeitleiste (Taste M).</summary>
    public MarkerList Markers { get; } = new();
    public ObservableCollection<MediaAssetItem> Assets { get; } = new();
    public IReadOnlyList<ProjectFormat> Formats => ProjectFormat.All;
    public MediaPlayer Player => _preview.Player;

    [ObservableProperty] public partial MediaAssetItem? SelectedAsset { get; set; }
    [ObservableProperty] public partial Guid? SelectedClipId { get; set; }
    /// <summary>Angeklickter Marker; Entf löscht dann den Marker statt eines Clips.</summary>
    [ObservableProperty] public partial Guid? SelectedMarkerId { get; set; }
    [ObservableProperty] public partial TimeSpan Playhead { get; set; }
    [ObservableProperty] public partial TimeSpan? InPoint { get; set; }
    [ObservableProperty] public partial TimeSpan? OutPoint { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScrubFrame))]
    public partial bool IsPlaying { get; set; }

    /// <summary>Einzelbild an der Abspielposition, angezeigt im Stillstand über dem Player (siehe PreviewController).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScrubFrame))]
    public partial BitmapImage? ScrubFrame { get; set; }

    public bool ShowScrubFrame => ScrubFrame is not null && !IsPlaying;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial string? InfoMessage { get; set; }
    [ObservableProperty] public partial bool IsExporting { get; set; }
    [ObservableProperty] public partial double ExportProgress { get; set; }
    [ObservableProperty] public partial ProjectFormat Format { get; set; }

    public string PlayheadText => Timecode.Format(Playhead, Format.FrameRate);
    public string DurationText => Timecode.Format(Timeline.Duration, Format.FrameRate);
    public bool HasClips => !Timeline.IsEmpty;
    public bool HasSelection => SelectedClipId is not null;
    public bool HasRange => InPoint is not null && OutPoint is not null && OutPoint > InPoint;
    public bool ShowEmptyHint => Timeline.IsEmpty;
    public double PreviewAspect => Format.AspectRatio;

    public string RangeText => (InPoint, OutPoint) switch
    {
        ({ } i, { } o) when o > i => $"In {Timecode.Format(i, Format.FrameRate)} · Out {Timecode.Format(o, Format.FrameRate)} · {Timecode.Format(o - i, Format.FrameRate)}",
        ({ } i, null) => $"In {Timecode.Format(i, Format.FrameRate)}",
        (null, { } o) => $"Out {Timecode.Format(o, Format.FrameRate)}",
        _ => "Kein Bereich (I / O setzen)",
    };

    public bool IsSelectedClipMuted => SelectedClipId is { } id && Timeline.Find(id)?.AudioMuted == true;

    public string PlayGlyph => IsPlaying ? "\uE769" : "\uE768";
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasInfo => !string.IsNullOrEmpty(InfoMessage);
    public bool CanExport => !Timeline.IsEmpty && !IsExporting;

    partial void OnPlayheadChanged(TimeSpan value) => OnPropertyChanged(nameof(PlayheadText));
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayGlyph));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnInfoMessageChanged(string? value) => OnPropertyChanged(nameof(HasInfo));
    partial void OnIsExportingChanged(bool value) => OnPropertyChanged(nameof(CanExport));
    partial void OnSelectedClipIdChanged(Guid? value)
    {
        if (value is not null) SelectedMarkerId = null;
        NotifyEditState();
    }

    partial void OnSelectedMarkerIdChanged(Guid? value)
    {
        if (value is not null) SelectedClipId = null;
        OnPropertyChanged(nameof(HasMarkerSelection));
    }

    public bool HasMarkerSelection => SelectedMarkerId is not null;
    partial void OnInPointChanged(TimeSpan? value) => NotifyRange();
    partial void OnOutPointChanged(TimeSpan? value) => NotifyRange();
    partial void OnSelectedAssetChanged(MediaAssetItem? value) => NotifyEditState();

    partial void OnFormatChanged(ProjectFormat value)
    {
        if (_loading) return;
        _formatChosenByUser = true;
        OnPropertyChanged(nameof(PreviewAspect));
        OnPropertyChanged(nameof(PlayheadText));
        OnPropertyChanged(nameof(DurationText));
        SchedulePreviewRefresh();
    }

    // ---------- Import ----------

    public async Task ImportFilesAsync(IReadOnlyList<StorageFile> files)
    {
        if (files.Count == 0) return;
        IsBusy = true;
        var failures = new List<string>();
        try
        {
            foreach (var file in files)
            {
                if (Assets.Any(a => string.Equals(a.Asset.Path, file.Path, StringComparison.OrdinalIgnoreCase)))
                    continue; // schon im Pool
                try
                {
                    var asset = await _import.ImportAsync(file);
                    Timeline.RegisterAsset(asset);
                    var item = new MediaAssetItem(asset);
                    Assets.Add(item);
                    SelectedAsset ??= item;
                    _ = LoadThumbnailAsync(item, file);
                    _ = _waveforms.LoadAsync(asset);
                }
                catch (MediaImportException ex)
                {
                    failures.Add(ex.Message);
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
        ErrorMessage = failures.Count > 0 ? string.Join(Environment.NewLine, failures) : null;
    }

    private static async Task LoadThumbnailAsync(MediaAssetItem item, StorageFile file)
    {
        try
        {
            var mode = item.Asset.Kind switch
            {
                MediaKind.Audio => ThumbnailMode.MusicView,
                MediaKind.Image => ThumbnailMode.PicturesView,
                _ => ThumbnailMode.VideosView,
            };
            using var thumb = await file.GetThumbnailAsync(mode, 160, ThumbnailOptions.UseCurrentScale);
            if (thumb is null) return;
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(thumb);
            item.Thumbnail = bmp;
        }
        catch
        {
            // Vorschaubild ist optional; Glyph bleibt sichtbar.
        }
    }

    /// <summary>Wie viele Clips auf der Timeline das Medium verwenden (für die Sicherheitsabfrage).</summary>
    public int CountClipsUsing(MediaAssetItem item) => Timeline.CountClipsUsing(item.Asset.Id);

    /// <summary>
    /// Entfernt ein Medium aus dem Pool, auch wenn es im Rückgängig-Verlauf vorkommt.
    /// Clips auf der Timeline, die es verwenden, werden mit entfernt.
    /// </summary>
    [RelayCommand]
    private void RemoveAsset(MediaAssetItem? item)
    {
        item ??= SelectedAsset;
        if (item is null) return;
        int removedClips = Timeline.RemoveAsset(item.Asset.Id);
        _preview.Builder.Forget(item.Asset.Id);
        _waveforms.Forget(item.Asset.Id);
        int index = Assets.IndexOf(item);
        Assets.Remove(item);
        if (SelectedAsset == item || SelectedAsset is null)
            SelectedAsset = Assets.Count == 0 ? null : Assets[Math.Clamp(index, 0, Assets.Count - 1)];
        InfoMessage = removedClips > 0
            ? $"„{item.Name}“ entfernt, dazu {removedClips} Clip(s) von der Timeline."
            : null;
    }

    /// <summary>Wellenform eines Mediums, sobald berechnet.</summary>
    public Waveform? GetWaveform(Guid assetId) => _waveforms.Get(assetId);

    /// <summary>Eine Wellenform ist fertig (auf dem UI-Thread).</summary>
    public event EventHandler? WaveformsChanged;

    // ---------- Timeline-Bearbeitung ----------

    [RelayCommand] private void AddToMainTrack() => AddSelectedAsset(Timeline.MainTrack, null);
    [RelayCommand] private void AddToOverlayTrack() => AddSelectedAsset(Timeline.OverlayTrack, Playhead);
    [RelayCommand] private void AddToAudioTrack() => AddSelectedAsset(Timeline.AudioTrack, Playhead);

    /// <summary>Doppelklick im Medienpool: ans Ende der passenden Spur (Audio -> A1, sonst V1).</summary>
    [RelayCommand]
    private void AddToDefaultTrack()
    {
        if (SelectedAsset is { } item)
            AddAsset(item.Asset.Id, Timeline.TrackFor(item.Asset.Kind, Timeline.MainTrack), null);
    }

    /// <summary>
    /// V1: ans Spurende anhängen. V2 und A1: am Abspielkopf einfügen (bzw. nächste freie Stelle).
    /// Audio landet immer auf A1, Video/Bild nie (das Modell leitet um, hier gibt es dazu einen Hinweis).
    /// </summary>
    public void AddAsset(Guid assetId, int track, TimeSpan? at)
    {
        try
        {
            var asset = Timeline.GetAsset(assetId);
            if (Timeline.IsEmpty && asset.Kind == MediaKind.Video && !_formatChosenByUser)
            {
                Format = ProjectFormat.SuggestFor(asset);
                _formatChosenByUser = false; // automatisch gewählt, darf beim nächsten leeren Projekt wieder angepasst werden
                InfoMessage = $"Projektformat an „{asset.DisplayName}“ angepasst: {Format.Name}. Änderbar oben rechts.";
            }
            var clip = Timeline.AddClip(assetId, track, at);
            SelectedClipId = clip.Id;
            if (clip.Track != track)
                InfoMessage = clip.Track == Timeline.AudioTrack
                    ? $"„{asset.DisplayName}“ ist reines Audio und liegt auf der Audiospur A1."
                    : $"A1 nimmt nur Audio auf, „{asset.DisplayName}“ liegt deshalb auf V1.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>
    /// Bild aus dem Schnellzugriff für die Timeline bereitstellen: es wird nur im Modell registriert, nicht in den
    /// Medienpool gelegt. Danach gilt es beim Ablegen wie ein normales Medium (Drag-Nutzlast „asset:{id}“).
    /// </summary>
    public void RegisterQuickImage(MediaAsset asset) => Timeline.RegisterAsset(asset);

    /// <summary>Doppelklick auf eine Schnellzugriff-Kachel: Bild ans Ende von V1.</summary>
    public void AddQuickImage(MediaAsset asset)
    {
        RegisterQuickImage(asset);
        AddAsset(asset.Id, Timeline.MainTrack, null);
    }

    private void AddSelectedAsset(int track, TimeSpan? at)
    {
        if (SelectedAsset is { } item) AddAsset(item.Asset.Id, track, at);
    }

    [RelayCommand]
    private void Split()
    {
        var ids = Timeline.Split(Playhead, SelectedClipId is { } id && Timeline.Find(id)?.Contains(Playhead) == true ? id : null);
        if (ids.Count == 0)
            InfoMessage = "Am Abspielkopf liegt kein Clip, der geteilt werden kann.";
        else
            SelectedClipId = ids[0];
    }

    /// <summary>Entf: löscht den angeklickten Marker, sonst den ausgewählten Clip (Lücke bleibt).</summary>
    [RelayCommand]
    private void DeleteSelection()
    {
        if (SelectedMarkerId is not null) DeleteMarker();
        else DeleteClip();
    }

    [RelayCommand]
    private void DeleteClip()
    {
        if (SelectedClipId is { } id) Timeline.RemoveClip(id, ripple: false);
    }

    [RelayCommand]
    private void RippleDeleteClip()
    {
        if (SelectedClipId is { } id) Timeline.RemoveClip(id, ripple: true);
    }

    [RelayCommand] private void SetInPoint() => InPoint = Playhead;
    [RelayCommand] private void SetOutPoint() => OutPoint = Playhead;

    [RelayCommand]
    private void ClearRange()
    {
        InPoint = null;
        OutPoint = null;
    }

    /// <summary>Schneidet den In/Out-Bereich auf allen Spuren heraus und schließt die Lücke.</summary>
    [RelayCommand]
    private void CutRange()
    {
        if (!HasRange)
        {
            InfoMessage = "Zuerst mit I und O einen Bereich markieren.";
            return;
        }
        var start = InPoint!.Value;
        var end = OutPoint!.Value;
        if (Timeline.CutRange(start, end))
        {
            Markers.CutRange(start, end);
            ClearRange();
            Seek(start);
        }
    }

    [RelayCommand]
    private void ToggleMute()
    {
        if (SelectedClipId is { } id && Timeline.Find(id) is { } c)
            Timeline.SetAudioMuted(id, !c.AudioMuted);
    }

    // ---------- Marker ----------

    /// <summary>
    /// M: Marker genau am Abspielkopf setzen. Während der Wiedergabe zählt die aktuelle Player-Position
    /// (nicht der bis zu 33 ms alte Stand des Positions-Timers). Liegt dort schon einer, wird er nur ausgewählt.
    /// </summary>
    [RelayCommand]
    private void AddMarker()
    {
        var at = _preview.IsPlaying ? _preview.Position : Playhead;
        if (at < TimeSpan.Zero) at = TimeSpan.Zero;
        at = Timecode.SnapToFrame(at, Format.FrameRate);
        if (!_preview.IsPlaying && at != Playhead) Playhead = at; // Anzeige und Marker deckungsgleich
        var marker = Markers.Add(at, out bool added);
        SelectedMarkerId = marker.Id;
        if (!added) InfoMessage = "An dieser Stelle liegt bereits ein Marker.";
    }

    [RelayCommand]
    private void DeleteMarker()
    {
        if (SelectedMarkerId is { } id && Markers.Remove(id)) SelectedMarkerId = null;
    }

    public void DeleteMarker(Guid id)
    {
        if (Markers.Remove(id) && SelectedMarkerId == id) SelectedMarkerId = null;
    }

    public void SetMarkerColor(Guid id, int colorIndex) => Markers.SetColor(id, colorIndex);

    /// <summary>Marker angeklickt: auswählen und den Abspielkopf dorthin setzen.</summary>
    public void SelectMarker(Guid? id)
    {
        SelectedMarkerId = id;
        if (id is { } m && Markers.Find(m) is { } marker) Seek(marker.Time);
    }

    [RelayCommand]
    private void GoToPreviousMarker()
    {
        if (Markers.Previous(Playhead) is { } m) SelectMarker(m.Id);
    }

    [RelayCommand]
    private void GoToNextMarker()
    {
        if (Markers.Next(Playhead) is { } m) SelectMarker(m.Id);
    }

    public bool CanUndo => Timeline.CanUndo;
    public bool CanRedo => Timeline.CanRedo;

    [RelayCommand(CanExecute = nameof(CanUndo))] private void Undo() => Timeline.Undo();
    [RelayCommand(CanExecute = nameof(CanRedo))] private void Redo() => Timeline.Redo();

    // ---------- Effekte ----------

    /// <summary>
    /// Effekt-Symbol wurde auf einen Clip gezogen. <paramref name="atHead"/> = vordere Clip-Hälfte (Einblendung bzw.
    /// Überblendung vom vorherigen Clip), sonst hintere (Ausblendung bzw. Überblendung zum nächsten Clip).
    /// </summary>
    public void ApplyEffectTool(Guid clipId, EffectTool tool, bool atHead, string? lutPath = null)
    {
        try
        {
            var (targetId, kind) = Timeline.ResolveTool(clipId, tool, atHead);
            var clip = Timeline.SetEffect(targetId, new ClipEffect { Kind = kind, LutPath = lutPath });
            SelectedClipId = clip.Id;
            var asset = Timeline.GetAsset(clip.AssetId);

            var hints = new List<string> { $"{ClipEffects.Name(kind)} auf „{asset.DisplayName}“." };
            if (ClipEffects.HasDuration(kind))
                hints.Add($"Dauer {ClipEffects.DurationOf(clip, kind).TotalSeconds:0.#} s, änderbar per Rechtsklick auf den Clip.");
            if (kind == ClipEffectKind.Crossfade)
                hints.Add(CrossfadeHint(clip));
            if (EffectPlanner.NeedsPeak(clip) && _waveforms.Get(clip.AssetId) is null)
                hints.Add("Der Pegel wird noch ermittelt, die Normalisierung greift gleich.");
            InfoMessage = string.Join(" ", hints.Where(h => h.Length > 0));
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            InfoMessage = ex.Message;
        }
    }

    private string CrossfadeHint(TimelineClip clip)
    {
        if (Timeline.PreviousAdjacent(clip) is not { } prev)
            return clip.Track == Timeline.OverlayTrack
                ? "Davor liegt kein Clip auf V2, deshalb wird über das Bild von V1 eingeblendet."
                : "Davor liegt kein Clip, deshalb wird aus Schwarz eingeblendet.";
        var prevAsset = Timeline.GetAsset(prev.AssetId);
        var wanted = ClipEffects.DurationOf(clip, ClipEffectKind.Crossfade);
        var handle = CompositionBuilder.TailLength(prevAsset, prev, wanted);
        if (handle >= wanted) return "";
        return handle <= TimeSpan.Zero
            ? $"„{prevAsset.DisplayName}“ hat hinter dem Schnitt kein Material mehr. Für eine echte Überblendung das Ende des vorherigen Clips etwas kürzen."
            : $"„{prevAsset.DisplayName}“ hat hinter dem Schnitt nur {handle.TotalSeconds:0.0#} s Material, der Rest der Überblendung kommt aus Schwarz.";
    }

    public void RemoveEffect(Guid clipId, ClipEffectKind kind)
    {
        if (Timeline.Find(clipId) is not null) Timeline.RemoveEffect(clipId, kind);
    }

    public void ClearEffects(Guid clipId)
    {
        if (Timeline.Find(clipId) is not null) Timeline.ClearEffects(clipId);
    }

    public void SetEffectDuration(Guid clipId, ClipEffectKind kind, TimeSpan duration)
    {
        if (Timeline.Find(clipId)?.GetEffect(kind) is { } e)
            Timeline.SetEffect(clipId, e with { Duration = duration });
    }

    /// <summary>Spitzenpegel des genutzten Quellbereichs aus der Wellenform (für „Ton/Sprache optimieren“).</summary>
    private double? PeakFor(TimelineClip clip) => _waveforms.Get(clip.AssetId)?.MaxIn(clip.SourceIn, clip.SourceOut);

    // ---------- Wiedergabe ----------

    [RelayCommand]
    private void PlayPause()
    {
        if (Timeline.IsEmpty) return;
        if (_preview.IsPlaying) _preview.Pause();
        else
        {
            if (Playhead >= Timeline.Duration) Seek(TimeSpan.Zero);
            _preview.Play(Playhead);
        }
    }

    [RelayCommand] private void StepForward() => Seek(Playhead + Timecode.FrameDuration(Format.FrameRate));
    [RelayCommand] private void StepBack() => Seek(Playhead - Timecode.FrameDuration(Format.FrameRate));
    [RelayCommand] private void GoToStart() => Seek(TimeSpan.Zero);
    [RelayCommand] private void GoToEnd() => Seek(Timeline.Duration);

    public void PausePlayback() => _preview.Pause();

    public void Seek(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t > Timeline.Duration) t = Timeline.Duration;
        if (Playhead == t)
            OnPropertyChanged(nameof(Playhead)); // Timeline-Anzeige zurücksetzen, falls sie hinter das Ende gezogen wurde
        else
            Playhead = t;
        // Während der Wiedergabe springt der Player (zusammengefasst). Im Stillstand zeigt die Vorschau
        // das gerenderte Einzelbild; der Player springt erst beim nächsten Start.
        if (_preview.IsPlaying) _preview.Seek(t);
        else _preview.RequestFrame(t);
    }

    private async Task ShowFrameAsync(PreviewStill frame)
    {
        using var image = frame.Image;
        int seq = ++_frameSeq;
        if (IsPlaying) return;
        try
        {
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(image);
            // Nur das zuletzt angeforderte Bild zeigen, falls ein älteres später fertig dekodiert wurde.
            if (!IsPlaying && seq == _frameSeq) ScrubFrame = bitmap;
        }
        catch (Exception)
        {
            ScrubFrame = null;
            _preview.Seek(frame.Position);
        }
    }

    private void OnPreviewFailed(string message)
    {
        // Ein Dekodierfehler im Vorschau-Stream ist oft vorübergehend (z. B. nach vielen Sprüngen).
        // Einmal neu aufbauen, erst bei einem zweiten Fehler melden.
        if (!_previewRetried && !Timeline.IsEmpty)
        {
            _previewRetried = true;
            SchedulePreviewRefresh();
            return;
        }
        ErrorMessage = $"Vorschau-Fehler: {message}";
    }

    private void OnPlaybackStateChanged(MediaPlaybackState state)
    {
        IsPlaying = state == MediaPlaybackState.Playing;
        if (IsPlaying) ScrubFrame = null;
        if (IsPlaying) _positionTimer.Start();
        else _positionTimer.Stop();
    }

    private void OnPositionTick()
    {
        var pos = _preview.Position;
        Playhead = pos;
        if (pos >= Timeline.Duration)
            _preview.Pause();
    }

    // ---------- Export ----------

    public EncodingSettings DefaultExportSettings() => new()
    {
        Width = Format.Width,
        Height = Format.Height,
        FrameRate = Format.FrameRate,
        VideoBitrateKbps = Format.Width * Format.Height >= 3840 * 2160 ? 40_000 : Format.Width * Format.Height <= 1280 * 720 ? 5_000 : 12_000,
    };

    public async Task ExportAsync(EncodingSettings settings, string targetPath)
    {
        if (IsExporting) return;
        _preview.Pause();
        _exportCts = new CancellationTokenSource();
        IsExporting = true;
        ExportProgress = 0;
        ErrorMessage = null;
        try
        {
            var progress = new Progress<double>(p => ExportProgress = p); // Progress<T> meldet auf dem UI-Thread
            // Normalisieren braucht den Pegel: fehlende Wellenformen vor dem Export fertig berechnen.
            foreach (var assetId in Timeline.AllClips.Where(EffectPlanner.NeedsPeak).Select(c => c.AssetId).Distinct().ToList())
                await _waveforms.LoadAsync(Timeline.GetAsset(assetId));
            await _export.ExportAsync(Timeline, settings, targetPath, progress, _exportCts.Token, PeakFor);
            if (Services.Sharing.RecordingsLocation.Contains(targetPath))
            {
                Services.Sharing.RecordingsLocation.NotifyFileAdded(targetPath);
                InfoMessage = $"Export abgeschlossen: {targetPath}. Die Datei steht im Tab „Recordings“ zum Download bereit.";
            }
            else
            {
                InfoMessage = $"Export abgeschlossen: {targetPath}";
            }
        }
        catch (OperationCanceledException)
        {
            InfoMessage = "Export abgebrochen.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Export fehlgeschlagen: {ex.Message}";
        }
        finally
        {
            IsExporting = false;
            _exportCts.Dispose();
            _exportCts = null;
        }
    }

    [RelayCommand]
    private void CancelExport() => _exportCts?.Cancel();

    // ---------- intern ----------

    private void OnTimelineChanged()
    {
        if (Timeline.IsEmpty) _formatChosenByUser = false;
        if (Playhead > Timeline.Duration) Playhead = Timeline.Duration;
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(ShowEmptyHint));
        OnPropertyChanged(nameof(CanExport));
        NotifyEditState();
        SchedulePreviewRefresh();
    }

    private void SchedulePreviewRefresh()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private async Task RefreshPreviewAsync()
    {
        try
        {
            // Vorschau in reduzierter Auflösung (max. 1280 px Kantenlänge), gleiches Seitenverhältnis wie der Export.
            double scale = Math.Min(1.0, 1280.0 / Math.Max(Format.Width, Format.Height));
            int w = Even(Format.Width * scale), h = Even(Format.Height * scale);
            await _preview.RefreshAsync(Timeline, w, h, Playhead);
            if (Timeline.IsEmpty) ScrubFrame = null;
            else if (!_preview.IsPlaying) _preview.RequestFrame(Playhead);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Vorschau konnte nicht erstellt werden: {ex.Message}";
        }
    }

    private void NotifyEditState()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsSelectedClipMuted));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private void NotifyRange()
    {
        OnPropertyChanged(nameof(HasRange));
        OnPropertyChanged(nameof(RangeText));
    }

    private static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);

    public async ValueTask DisposeAsync()
    {
        _exportCts?.Cancel();
        _refreshTimer.Stop();
        _positionTimer.Stop();
        // Kurz warten, damit ein abgebrochener Export seine temporäre Datei aufräumen kann.
        for (int i = 0; i < 20 && IsExporting; i++)
            await Task.Delay(100);
        _waveforms.Dispose();
        _preview.Dispose();
    }
}
