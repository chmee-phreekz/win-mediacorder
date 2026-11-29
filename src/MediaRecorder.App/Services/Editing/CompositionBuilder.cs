using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using MediaRecorder.App.Services.Recording;
using MediaRecorder.Core.Editing;
using MediaRecorder.Core.Effects;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Media.Editing;
using Windows.Media.Effects;
using Windows.Storage;

namespace MediaRecorder.App.Services.Editing;

/// <summary>
/// Übersetzt das Timeline-Modell in eine Windows.Media.Editing.MediaComposition (Media Foundation),
/// dieselbe Medienbasis wie die Aufnahmeseite (MediaCapture).
///
/// Abbildung:
/// - Grundbild: ein schwarzes Standbild in exakt der Ausgabegröße über die ganze Länge.
///   Damit ist das Koordinatensystem der Komposition immer genau die Ausgabegröße.
/// - V1 und V2 -> je eine MediaOverlayLayer (V2 darüber). Jedes Overlay bekommt per AspectFit das größte
///   unverzerrte Rechteck in diesem Koordinatensystem.
/// - Audiospur A1 (reine Audiodateien) -> je Clip ein BackgroundAudioTrack mit passender Verzögerung,
///   gemischt mit dem Ton der Videoclips auf V1/V2.
///
/// Effekte (siehe Core/Editing/ClipEffect.cs):
/// - Farblook: der vorhandene LutEffect (wie auf der Aufnahmeseite) als Video-Effekt des Clips.
/// - Schwarzblenden und Überblendung: ClipVideoEffect. Für die Überblendung liegt unter der Spur eine eigene Ebene
///   mit dem „Nachlauf“ des vorherigen Clips (Material hinter seinem Ende, ohne Ton); der Clip selbst wird darüber
///   von durchsichtig auf deckend eingeblendet.
/// - Toneffekte: ClipAudioEffect am Clip (Videoton) bzw. an der BackgroundAudioTrack (A1).
///
/// Warum nicht V1 direkt als MediaComposition.Clips: Die Komposition übernimmt dann Größe und
/// Seitenverhältnis des ersten Clips als Bezugsraum für Overlay-Positionen. Bei Clips mit anderem Format
/// als das Projekt (oder schwarzen Lückenclips ohne feste Größe) wurde V2 dadurch verzerrt dargestellt.
/// </summary>
public sealed class CompositionBuilder
{
    private readonly Dictionary<Guid, StorageFile> _files = new();
    private readonly Dictionary<Guid, MediaClip> _videoClips = new();
    private readonly Dictionary<Guid, BackgroundAudioTrack> _audioTracks = new();
    private readonly Dictionary<(int, int), StorageFile> _baseImages = new();
    private readonly List<IPropertySet> _effectProperties = new();

    /// <summary>Kürzeste Nachlauf-Länge, die für eine Überblendung noch genutzt wird.</summary>
    private static readonly TimeSpan MinHandle = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// Spitzenpegel (linear 0…1) im genutzten Quellbereich eines Clips, für die Normalisierung der Toneffekte.
    /// null = (noch) unbekannt, dann wird nicht normalisiert.
    /// </summary>
    public Func<TimelineClip, double?>? PeakProvider { get; set; }

    /// <summary>Parameter-Sätze der Effekte des letzten Aufbaus (die Effekte melden dort ihre Zeitbasis zurück).</summary>
    public IReadOnlyList<IPropertySet> EffectProperties => _effectProperties;

    /// <summary>
    /// Optional erzwungene Zeitbasis der Clip-Effekte (Umgebungsvariable MEDIARECORDER_EFFECT_TIMEBASE =
    /// Source, Clip oder Composition). Nur für den Fall, dass die automatische Erkennung auf einem System danebenliegt.
    /// </summary>
    private static readonly int ForcedTimeBase =
        Enum.TryParse<ClipTimeBase>(Environment.GetEnvironmentVariable("MEDIARECORDER_EFFECT_TIMEBASE"), true, out var b) ? (int)b : -1;

    /// <param name="width">Ausgabebreite; alle Positionen werden in diesem Pixelraum berechnet.</param>
    /// <param name="height">Ausgabehöhe.</param>
    public async Task<MediaComposition> BuildAsync(Timeline timeline, int width, int height)
    {
        var composition = new MediaComposition();
        var total = timeline.Duration;
        if (total <= TimeSpan.Zero) return composition;

        composition.Clips.Add(await MediaClip.CreateFromImageFileAsync(await GetBaseImageAsync(width, height), total));
        _effectProperties.Clear();

        foreach (int track in new[] { Timeline.MainTrack, Timeline.OverlayTrack })
        {
            var tails = new MediaOverlayLayer(); // Nachläufe für Überblendungen, unter der Spur
            var layer = new MediaOverlayLayer();
            foreach (var c in timeline.GetClips(track))
            {
                var asset = timeline.GetAsset(c.AssetId);
                if (asset.Kind == MediaKind.Audio) continue; // gehört auf A1, siehe unten

                var plan = EffectPlanner.Video(c);
                var clip = await CreateVideoClipAsync(asset, c);
                AddVideoEffects(clip, asset, c, plan);
                bool audio = asset.HasAudio && !c.AudioMuted;
                if (audio) AddAudioEffect(clip.AudioEffectDefinitions, asset, c);

                layer.Overlays.Add(new MediaOverlay(clip)
                {
                    Position = Fit(asset, width, height),
                    Delay = c.Start,
                    Opacity = 1.0,
                    AudioEnabled = audio,
                });

                if (plan.CrossfadeIn > TimeSpan.Zero && timeline.PreviousAdjacent(c) is { } prev
                    && await CreateTailAsync(timeline.GetAsset(prev.AssetId), prev, plan.CrossfadeIn) is { } tail)
                {
                    tails.Overlays.Add(new MediaOverlay(tail)
                    {
                        Position = Fit(timeline.GetAsset(prev.AssetId), width, height),
                        Delay = prev.End,
                        Opacity = 1.0,
                        AudioEnabled = false,
                    });
                }
            }
            if (tails.Overlays.Count > 0)
                composition.OverlayLayers.Add(tails);
            if (layer.Overlays.Count > 0)
                composition.OverlayLayers.Add(layer);
        }

        foreach (var c in timeline.GetClips(Timeline.AudioTrack))
        {
            var asset = timeline.GetAsset(c.AssetId);
            if (asset.Kind == MediaKind.Audio)
            {
                var track = await CreateAudioAsync(asset, c);
                if (!c.AudioMuted) AddAudioEffect(track.AudioEffectDefinitions, asset, c);
                composition.BackgroundAudioTracks.Add(track);
            }
        }

        return composition;
    }

    private static Rect Fit(MediaAsset asset, int width, int height)
    {
        var r = Geometry.AspectFitPixels(asset.Width, asset.Height, width, height);
        return new Rect(r.X, r.Y, r.Width, r.Height);
    }

    // ---------- Effekte ----------

    /// <summary>Zeitbezug für die Clip-Effekte. Bilder beginnen in ihrer „Quelle“ immer bei 0.</summary>
    private PropertySet Timing(MediaAsset asset, TimelineClip c)
    {
        var p = new PropertySet
        {
            [EffectKeys.SourceIn] = (asset.Kind == MediaKind.Image ? TimeSpan.Zero : c.SourceIn).Ticks,
            [EffectKeys.TimelineStart] = c.Start.Ticks,
            [EffectKeys.Duration] = c.Duration.Ticks,
            [EffectKeys.ForceTimeBase] = ForcedTimeBase,
        };
        _effectProperties.Add(p);
        return p;
    }

    private void AddVideoEffects(MediaClip clip, MediaAsset asset, TimelineClip c, VideoEffectPlan plan)
    {
        if (plan.NeedsLut)
            clip.VideoEffectDefinitions.Add(LutDefinition(plan.LutPath!));

        if (plan.NeedsFade)
        {
            var p = Timing(asset, c);
            p[EffectKeys.FadeIn] = plan.FadeIn.Ticks;
            p[EffectKeys.FadeOut] = plan.FadeOut.Ticks;
            p[EffectKeys.CrossfadeIn] = plan.CrossfadeIn.Ticks;
            clip.VideoEffectDefinitions.Add(new VideoEffectDefinition(EffectRegistration.ClipVideoClassId, p));
        }
    }

    private static VideoEffectDefinition LutDefinition(string path) => new(EffectRegistration.LutClassId, new PropertySet
    {
        [EffectKeys.LutEnabled] = true,
        [EffectKeys.LutPath] = path,
        [EffectKeys.LutVersion] = 1,
        [EffectKeys.LutLoadSynchronously] = true,
    });

    private void AddAudioEffect(IList<IAudioEffectDefinition> target, MediaAsset asset, TimelineClip c)
    {
        double? peak = EffectPlanner.NeedsPeak(c) ? PeakProvider?.Invoke(c) : null;
        if (EffectPlanner.Audio(c, peak) is not { } chain) return;

        var p = Timing(asset, c);
        p[EffectKeys.HighPassHz] = chain.HighPassHz;
        p[EffectKeys.LowPassHz] = chain.LowPassHz;
        p[EffectKeys.PreGainDb] = chain.PreGainDb;
        p[EffectKeys.CompressorEnabled] = chain.Compressor.Enabled;
        p[EffectKeys.CompressorThresholdDb] = chain.Compressor.ThresholdDb;
        p[EffectKeys.CompressorRatio] = chain.Compressor.Ratio;
        p[EffectKeys.CompressorGainDb] = chain.Compressor.GainDb;
        p[EffectKeys.AudioFadeIn] = chain.FadeIn.Ticks;
        p[EffectKeys.AudioFadeOut] = chain.FadeOut.Ticks;
        target.Add(new AudioEffectDefinition(EffectRegistration.ClipAudioClassId, p));
    }

    /// <summary>
    /// Nachlauf des vorherigen Clips für eine Überblendung: das Quellmaterial direkt hinter seinem Ende, höchstens
    /// <paramref name="length"/> lang. Null, wenn die Quelle dort zu Ende ist (dann blendet der Clip aus der Spur darunter ein).
    /// </summary>
    private async Task<MediaClip?> CreateTailAsync(MediaAsset asset, TimelineClip prev, TimeSpan length)
    {
        if (asset.Kind == MediaKind.Audio) return null;
        var handle = TailLength(asset, prev, length);
        if (handle < MinHandle) return null;

        MediaClip tail;
        if (asset.Kind == MediaKind.Image)
        {
            tail = await MediaClip.CreateFromImageFileAsync(await GetFileAsync(asset), handle);
        }
        else
        {
            var template = await GetVideoTemplateAsync(asset);
            tail = template.Clone();
            tail.TrimTimeFromStart = prev.SourceOut;
            tail.TrimTimeFromEnd = Positive(template.OriginalDuration - (prev.SourceOut + handle));
            tail.Volume = 0;
        }
        // Gleicher Look wie der vorherige Clip, aber ohne dessen Blenden.
        if (prev.GetEffect(ClipEffectKind.ColorLut)?.LutPath is { Length: > 0 } lut)
            tail.VideoEffectDefinitions.Add(LutDefinition(lut));
        return tail;
    }

    /// <summary>Wie viel Material hinter dem Ende von <paramref name="prev"/> für eine Überblendung bereitsteht.</summary>
    public static TimeSpan TailLength(MediaAsset asset, TimelineClip prev, TimeSpan wanted)
    {
        if (asset.Kind == MediaKind.Image) return wanted;
        var available = asset.Duration - prev.SourceOut;
        return available < wanted ? Positive(available) : wanted;
    }

    /// <summary>Schwarzes PNG in Ausgabegröße, einmal pro Größe im Temp-Ordner erzeugt.</summary>
    private async Task<StorageFile> GetBaseImageAsync(int width, int height)
    {
        if (_baseImages.TryGetValue((width, height), out var cached)) return cached;
        var dir = Path.Combine(Path.GetTempPath(), "MediaRecorder");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"base_{width}x{height}.png");
        if (!File.Exists(path))
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, SolidPng.Create(width, height));
            File.Move(tmp, path, overwrite: true);
        }
        var file = await StorageFile.GetFileFromPathAsync(path);
        _baseImages[(width, height)] = file;
        return file;
    }

    /// <summary>Gibt zwischengespeicherte Dateien/Clips frei, z. B. nachdem ein Medium aus dem Pool entfernt wurde.</summary>
    public void Forget(Guid assetId)
    {
        _files.Remove(assetId);
        _videoClips.Remove(assetId);
        _audioTracks.Remove(assetId);
    }

    private async Task<MediaClip> CreateVideoClipAsync(MediaAsset asset, TimelineClip c)
    {
        var file = await GetFileAsync(asset);
        if (asset.Kind == MediaKind.Image)
            return await MediaClip.CreateFromImageFileAsync(file, c.Duration);

        var template = await GetVideoTemplateAsync(asset);

        // Jeder Einsatz braucht eine eigene Instanz; Clone() spart das erneute Öffnen der Datei.
        var clip = template.Clone();
        clip.TrimTimeFromStart = c.SourceIn;
        clip.TrimTimeFromEnd = Positive(template.OriginalDuration - c.SourceOut);
        clip.Volume = c.AudioMuted ? 0.0 : 1.0;
        return clip;
    }

    private async Task<MediaClip> GetVideoTemplateAsync(MediaAsset asset)
    {
        if (!_videoClips.TryGetValue(asset.Id, out var template))
        {
            template = await MediaClip.CreateFromFileAsync(await GetFileAsync(asset));
            _videoClips[asset.Id] = template;
        }
        return template;
    }

    private async Task<BackgroundAudioTrack> CreateAudioAsync(MediaAsset asset, TimelineClip c)
    {
        if (!_audioTracks.TryGetValue(asset.Id, out var template))
        {
            template = await BackgroundAudioTrack.CreateFromFileAsync(await GetFileAsync(asset));
            _audioTracks[asset.Id] = template;
        }
        var track = template.Clone();
        track.TrimTimeFromStart = c.SourceIn;
        track.TrimTimeFromEnd = Positive(template.OriginalDuration - c.SourceOut);
        track.Delay = c.Start;
        track.Volume = c.AudioMuted ? 0.0 : 1.0;
        return track;
    }

    private async Task<StorageFile> GetFileAsync(MediaAsset asset)
    {
        if (!_files.TryGetValue(asset.Id, out var file))
        {
            try
            {
                file = await StorageFile.GetFileFromPathAsync(asset.Path);
            }
            catch (Exception ex) when (ex is System.IO.FileNotFoundException or UnauthorizedAccessException)
            {
                throw new MediaImportException($"Datei nicht mehr verfügbar: {asset.Path}", ex);
            }
            _files[asset.Id] = file;
        }
        return file;
    }

    private static TimeSpan Positive(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;
}
