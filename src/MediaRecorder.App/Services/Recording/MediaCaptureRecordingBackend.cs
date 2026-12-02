using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Devices;
using MediaRecorder.Core.Encoding;
using MediaRecorder.Core.Recording;
using MediaRecorder.Core.Video;
using Windows.Graphics.Imaging;
using MediaRecorder.App.Services;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.Devices;
using Windows.Foundation.Collections;
using Windows.Media.Effects;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage;

namespace MediaRecorder.App.Services.Recording;

/// <summary>
/// Aufnahme über Windows.Media.Capture (Media Foundation, Hardware-Encoder wo vorhanden).
///
/// Robustheit:
/// - Alle Zustandswechsel laufen durch ein Semaphore, Doppelklicks oder Start während Stop sind harmlos.
/// - MediaCapture.Failed (Gerät abgezogen, Treiberfehler) finalisiert die laufende Datei so weit möglich und meldet Faulted.
/// - RecordLimitationExceeded wird abgefangen.
/// - Freier Speicher wird alle 2 s geprüft; unter der Schwelle wird sauber gestoppt, damit die MP4 lesbar bleibt.
/// - Bestehende Dateien werden nie überschrieben.
/// </summary>
public sealed class MediaCaptureRecordingBackend : IRecordingBackend
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MediaCapture? _capture;
    private MediaFrameSource? _previewSource;
    private MediaPlayer? _previewPlayer;
    private MediaSource? _previewMediaSource;
    private LowLagMediaRecording? _recording;
    private string? _currentFile;
    private Timer? _diskTimer;
    private bool _hasAudio;
    private MediaCaptureFailedEventHandler? _failedHandler;

    public bool HasAudio => _capture is not null && _hasAudio;

    /// <summary>
    /// Kompatibilitätsmodus: Gerät so schlicht öffnen wie die Windows-Kamera-App (Puffer im Arbeitsspeicher,
    /// keine eigenen Effekte). Für Geräte, deren Treiber oder Kameradienst mit dem normalen Weg abstürzt.
    /// </summary>
    public bool CompatibilityMode { get; set; }
    private List<(VideoCaptureFormat Format, VideoEncodingProperties Props)> _formats = new();
    private VideoEncodingProperties? _currentProps;
    private RecordingState _state = RecordingState.Idle;

    public long MinimumFreeSpaceMb { get; set; } = 1024;

    // ---------------------------------------------------------------- Kompressor

    /// <summary>Name der registrierungsfreien WinRT-Klasse (app.manifest).</summary>
    private const string CompressorEffectClass = EffectRegistration.CompressorClassId;

    private CompressorSettings _compressorSettings = new();
    private PropertySet? _compressorProps;
    private int _compressorVersion;

    public bool IsCompressorActive { get; private set; }
    public string? CompressorError { get; private set; }

    public void SetCompressor(CompressorSettings settings)
    {
        _compressorSettings = settings.Clamped();
        WriteCompressorProps();
        // Erst eingeschaltet wird der Effekt eingebunden (nicht schon beim Öffnen des Geräts).
        if (NeedAudioEffect && !IsCompressorActive && !_compressorAttempted && _capture is not null && _hasAudio)
            _ = EnsureCompressorAsync();
    }

    /// <summary>
    /// Der Audioeffekt wird gebraucht, wenn Input-Gain/Kompressor/Lift wirken sollen oder der Ton wegen der LUT
    /// verzögert werden muss.
    /// </summary>
    private bool NeedAudioEffect => _compressorSettings.IsActive || WantedAudioDelayMs > 0;

    /// <summary>
    /// Tonverzögerung, die die Einstellungen gerade verlangen: nur wenn die LUT eingeschaltet ist, geladen wurde und
    /// im Aufnahmepfad eingebunden ist (sonst kommt das Bild auch nicht später).
    /// </summary>
    private double WantedAudioDelayMs
    {
        get
        {
            if (!(IsLutEffectActive && WantLutEffect && _previewTable is not null)) return 0;
            var fr = _currentProps?.FrameRate;
            double fps = fr is { Numerator: > 0, Denominator: > 0 } ? (double)fr.Numerator / fr.Denominator : 30;
            return AudioDelayLine.FramesToMs(_lutSettings.AudioDelayFrames, fps);
        }
    }

    /// <summary>Zuletzt an den Effekt übergebene Verzögerung. Während einer Aufnahme bleibt sie fest (kein Sprung im Ton).</summary>
    private double _audioDelayMsWritten;

    /// <summary>Tonverzögerung, die im Aufnahmepfad wirkt (0, wenn der Audioeffekt nicht eingebunden ist).</summary>
    public double AudioDelayMs => IsCompressorActive ? _audioDelayMsWritten : 0;

    /// <summary>Tonverzögerung gewünscht, aber der Audioeffekt ist nicht eingebunden.</summary>
    public bool IsAudioDelayMissing => WantedAudioDelayMs > 0 && _hasAudio && !IsCompressorActive;

    public void SetLutAudioDelay(int frames)
    {
        _lutSettings = (_lutSettings with { AudioDelayFrames = frames }).Clamped();
        WriteCompressorProps();
        if (NeedAudioEffect && !IsCompressorActive && !_compressorAttempted && _capture is not null && _hasAudio)
            _ = EnsureCompressorAsync();
    }

    private async Task EnsureCompressorAsync()
    {
        try
        {
            await _gate.WaitAsync();
            try
            {
                if (_capture is null || !_hasAudio || IsCompressorActive || _compressorAttempted || !NeedAudioEffect) return;
                if (_state != RecordingState.Previewing || CompatibilityMode) return; // nie während der Aufnahme umbauen
                await AttachCompressorAsync();
            }
            finally { _gate.Release(); }
            EffectsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Kompressor nachträglich einbinden");
        }
    }

    /// <summary>Überträgt die Werte in das PropertySet, das der Effekt bei jedem Audiopuffer prüft.</summary>
    private void WriteCompressorProps()
    {
        var p = _compressorProps;
        if (p is null) return;
        var s = _compressorSettings;
        p["Enabled"] = s.Enabled;
        p["ThresholdDb"] = s.ThresholdDb;
        p["Ratio"] = s.Ratio;
        p["GainDb"] = s.GainDb;
        p["InputGainDb"] = s.InputGainDb;
        p["ApplyGainsWhenBypassed"] = s.ApplyGainsWhenBypassed;
        if (_state is not (RecordingState.Recording or RecordingState.Paused))
            _audioDelayMsWritten = WantedAudioDelayMs;
        p["AudioDelayMs"] = _audioDelayMsWritten;
        p["Version"] = System.Threading.Interlocked.Increment(ref _compressorVersion);
    }

    // ---------------------------------------------------------------- LUT

    private LutSettings _lutSettings = new();
    private BgraLutTable? _previewTable;
    private PropertySet? _lutProps;
    private int _lutVersion;
    private LutPreviewRenderer? _lutPreview;

    public bool IsLutEffectActive { get; private set; }
    public string? LutEffectError { get; private set; }
    public bool IsLutPreviewActive => _lutPreview is not null;
    private bool WantLutEffect => _lutSettings.Enabled && !string.IsNullOrEmpty(_lutSettings.Path);
    private bool _lutAttempted;
    private bool _compressorAttempted;

    /// <summary>Einbindung von Kompressor oder LUT hat sich geändert (Hintergrund-Thread).</summary>
    public event EventHandler? EffectsChanged;
    public event EventHandler<bool>? LutPreviewActiveChanged;
    public event EventHandler<SoftwareBitmap>? LutPreviewFrame;

    public async Task SetLutAsync(LutSettings settings)
    {
        BgraLutTable? table = null;
        if (settings.Enabled && !string.IsNullOrEmpty(settings.Path))
        {
            // Datei prüfen und Vorschau-Tabelle bauen, bevor irgendetwas umgeschaltet wird.
            table = await Task.Run(() => new BgraLutTable(CubeLut.Load(settings.Path!)));
        }

        await _gate.WaitAsync();
        try
        {
            _lutSettings = settings.Clamped();
            _previewTable = table;
            WriteLutProps();
            if (WantLutEffect && !IsLutEffectActive && !_lutAttempted && _capture is not null && _state == RecordingState.Previewing && !CompatibilityMode)
            {
                await AttachLutAsync();
                EffectsChanged?.Invoke(this, EventArgs.Empty);
            }
            WriteCompressorProps(); // Tonverzögerung folgt der LUT
            await UpdateLutPreviewAsync();
        }
        finally { _gate.Release(); }

        // Tonverzögerung braucht den Audioeffekt; außerhalb des Gates einbinden (EnsureCompressorAsync wartet selbst darauf).
        if (NeedAudioEffect && !IsCompressorActive && !_compressorAttempted && _capture is not null && _hasAudio)
            await EnsureCompressorAsync();
    }

    private void WriteLutProps()
    {
        var p = _lutProps;
        if (p is null) return;
        p["Enabled"] = _lutSettings.Enabled && _previewTable is not null;
        p["LutPath"] = _lutSettings.Path ?? "";
        p["Version"] = Interlocked.Increment(ref _lutVersion);
    }

    /// <summary>Muss unter _gate laufen.</summary>
    private async Task UpdateLutPreviewAsync()
    {
        bool want = _previewTable is not null && _capture is not null && _previewSource is not null;
        if (want && _lutPreview is not null)
        {
            _lutPreview.SetTable(_previewTable!);
            return;
        }
        if (!want)
        {
            await StopLutPreviewAsync();
            return;
        }

        try
        {
            var props = _currentProps;
            ErrorReporter.Step("Kamera: LUT-Vorschau starten");
            var renderer = await LutPreviewRenderer.StartAsync(_capture!, _previewSource!,
                props?.Width ?? 0, props?.Height ?? 0, _previewTable!);
            renderer.FrameReady += (_, bmp) => LutPreviewFrame?.Invoke(this, bmp);
            _lutPreview = renderer;
            try { _previewPlayer?.Pause(); } catch { } // MediaPlayer-Vorschau ruht, solange die LUT-Vorschau läuft
            LutPreviewActiveChanged?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            // Vorschau ohne LUT ist besser als keine Vorschau.
            ErrorReporter.Log(ex, "LUT-Vorschau starten");
            LutEffectError ??= "LUT-Vorschau nicht verfügbar: " + ex.Message;
        }
    }

    /// <summary>Muss unter _gate laufen.</summary>
    /// <param name="restartPlayerPreview">
    /// True: die normale Vorschau neu aufbauen. Ein pausierter Live-MediaPlayer setzt nach Play() oft nicht
    /// fort und bleibt schwarz, deshalb wird die Quelle neu erzeugt statt nur fortgesetzt.
    /// </param>
    private async Task StopLutPreviewAsync(bool restartPlayerPreview = true)
    {
        var r = _lutPreview;
        if (r is null) return;
        _lutPreview = null;
        try { await r.DisposeAsync(); } catch { }
        if (restartPlayerPreview && _capture is not null)
        {
            try { await StartPreviewAsync(); }
            catch (Exception ex) { ErrorReporter.Log(ex, "Vorschau nach LUT neu starten"); }
        }
        LutPreviewActiveChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Vorschau nach einer Pause (z.B. Rückkehr von der Schnittseite) neu verbinden.
    /// Läuft die LUT-Vorschau, ist nichts zu tun.
    /// </summary>
    public async Task RefreshPreviewAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_capture is null || _lutPreview is not null) return;
            await StartPreviewAsync();
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Vorschau neu verbinden");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Muss unter _gate laufen. Ein Fehlschlag wird nur protokolliert, die Aufnahme bleibt möglich.</summary>
    private async Task AttachLutAsync()
    {
        IsLutEffectActive = false;
        LutEffectError = null;
        _lutAttempted = true;
        try
        {
            _lutProps = new PropertySet();
            WriteLutProps();
            ErrorReporter.Step("Kamera: LUT-Effekt einbinden");
            await _capture!.AddVideoEffectAsync(new VideoEffectDefinition(EffectRegistration.LutClassId, _lutProps), MediaStreamType.VideoRecord);
            IsLutEffectActive = true;
        }
        catch (Exception ex)
        {
            _lutProps = null;
            ErrorReporter.Log(ex, "LUT-Effekt einbinden");
            LutEffectError = EffectDiagnostics.Describe(EffectRegistration.LutClassId, ex);
        }
    }

    /// <summary>Muss unter _gate laufen. Ein Fehlschlag wird nur protokolliert, die Aufnahme bleibt möglich.</summary>
    private async Task AttachCompressorAsync()
    {
        IsCompressorActive = false;
        CompressorError = null;
        _compressorAttempted = true;
        try
        {
            _compressorProps = new PropertySet();
            WriteCompressorProps();
            ErrorReporter.Step("Kamera: Kompressor einbinden");
            await _capture!.AddAudioEffectAsync(new AudioEffectDefinition(CompressorEffectClass, _compressorProps));
            IsCompressorActive = true;
        }
        catch (Exception ex)
        {
            // Aufnahme bleibt möglich, nur ohne Kompressor. Häufigste Ursache: WinRT.Host.dll fehlt im Ausgabeordner.
            _compressorProps = null;
            ErrorReporter.Log(ex, "Kompressor-Effekt einbinden");
            CompressorError = EffectDiagnostics.Describe(CompressorEffectClass, ex);
        }
    }

    public RecordingState State => _state;
    public event EventHandler<RecordingState>? StateChanged;
    public event EventHandler<RecordingFault>? Faulted;

    public IReadOnlyList<VideoCaptureFormat> SupportedFormats => _formats.Select(f => f.Format).ToList();

    /// <summary>Format, mit dem das Gerät gerade läuft (nach dem Öffnen: Standardformat des Treibers).</summary>
    public VideoCaptureFormat? CurrentFormat
    {
        get
        {
            var p = _currentProps;
            if (p is null) return null;
            return _formats.FirstOrDefault(f => ReferenceEquals(f.Props, p)).Format
                ?? _formats.FirstOrDefault(f => f.Props.Width == p.Width && f.Props.Height == p.Height
                       && f.Props.FrameRate.Numerator * p.FrameRate.Denominator == p.FrameRate.Numerator * f.Props.FrameRate.Denominator
                       && NormalizeSubtype(f.Props.Subtype) == NormalizeSubtype(p.Subtype)).Format;
        }
    }
    public MediaPlayer? PreviewPlayer => _previewPlayer;

    private void SetState(RecordingState s)
    {
        if (_state == s) return;
        _state = s;
        StateChanged?.Invoke(this, s);
    }

    // ---------------------------------------------------------------- Initialisierung

    public async Task InitializeAsync(string videoDeviceId, string? audioDeviceId)
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync(finalizeOnly: false);
            await ReleaseCaptureAsync();
            SetState(RecordingState.Initializing);

            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = videoDeviceId,
                StreamingCaptureMode = audioDeviceId is null
                    ? StreamingCaptureMode.Video
                    : StreamingCaptureMode.AudioAndVideo,
                SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                MemoryPreference = CompatibilityMode ? MediaCaptureMemoryPreference.Cpu : MediaCaptureMemoryPreference.Auto,
                PhotoCaptureSource = PhotoCaptureSource.Auto,
            };
            if (audioDeviceId is not null)
                settings.AudioDeviceId = audioDeviceId;
            _hasAudio = audioDeviceId is not null;

            ErrorReporter.Step($"Kamera: öffnen (Video {videoDeviceId}, Audio {audioDeviceId ?? "keins"}, " +
                               $"Modus {(CompatibilityMode ? "kompatibel" : "normal")})");
            var capture = new MediaCapture();
            Interlocked.Exchange(ref _failedHandled, 0);
            try
            {
                await capture.InitializeAsync(settings);
                ErrorReporter.Step("Kamera: InitializeAsync fertig");
            }
            catch (UnauthorizedAccessException ex)
            {
                capture.Dispose();
                throw new InvalidOperationException(
                    "Kein Zugriff auf Kamera oder Mikrofon. Bitte unter Windows-Einstellungen > Datenschutz > Kamera/Mikrofon den Zugriff für Desktop-Apps erlauben.", ex);
            }
            catch (Exception ex) when ((uint)ex.HResult == 0xC00D3704 /* MF_E_HW_MFT_FAILED_START_STREAMING */
                                     || (uint)ex.HResult == 0xC00DABE4 /* MF_E_VIDEO_RECORDING_DEVICE_IN_USE */)
            {
                capture.Dispose();
                throw new InvalidOperationException("Das Videogerät wird gerade von einer anderen Anwendung verwendet.", ex);
            }

            _capture = capture;
            // Eigener Handler pro Gerät: der "sender" im Failed-Ereignis ist ein neues Wrapper-Objekt und lässt sich
            // nicht per ReferenceEquals mit _capture vergleichen (in 1.61 blieb ein abgestürztes Gerät deshalb offen).
            _failedHandler = (_, e) => OnCaptureFailed(capture, e);
            _capture.Failed += _failedHandler;
            _capture.RecordLimitationExceeded += OnRecordLimitationExceeded;
            ErrorReporter.Log(null, $"Gerät geöffnet (Audio: {(_hasAudio ? "ja" : "nein")})");

            LoadFormats();
            LogDeviceDetails();
            // Effekte nur einbinden, wenn sie eingeschaltet sind: ein Effekt, der sich auf diesem Rechner nicht
            // aktivieren lässt, soll die normale Aufnahme nicht berühren.
            ResetEffects();
            if (!CompatibilityMode)
            {
                if (WantLutEffect) await AttachLutAsync();
                if (_hasAudio && NeedAudioEffect) await AttachCompressorAsync();
            }
            await StartPreviewAsync();
            if (!CompatibilityMode) await UpdateLutPreviewAsync();
            SetState(RecordingState.Previewing);
            ErrorReporter.Step("Kamera: Vorschau läuft");
        }
        catch
        {
            await ReleaseCaptureAsync();
            SetState(RecordingState.Faulted);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void LoadFormats()
    {
        var ctrl = _capture!.VideoDeviceController;
        _formats = ctrl.GetAvailableMediaStreamProperties(MediaStreamType.VideoRecord)
            .OfType<VideoEncodingProperties>()
            .Where(p => p.Width > 0 && p.Height > 0 && p.FrameRate.Denominator > 0)
            .Select(p => (Format: new VideoCaptureFormat(p.Width, p.Height,
                                (double)p.FrameRate.Numerator / p.FrameRate.Denominator,
                                NormalizeSubtype(p.Subtype)), Props: p))
            .GroupBy(x => VideoFormatKey.For(x.Format))
            .Select(g => g.First())
            .OrderByDescending(x => x.Format.Width * x.Format.Height)
            .ThenByDescending(x => x.Format.FrameRate)
            .ThenBy(x => x.Format.IsCompressed) // unkomprimiert (NV12/YUY2) bevorzugen
            .ToList();

        _currentProps = ctrl.GetMediaStreamProperties(MediaStreamType.VideoRecord) as VideoEncodingProperties;
    }

    /// <summary>Was das Gerät meldet: Quellen, aktuelles Format, Anzahl Formate. Nur fürs Protokoll, wirft nie.</summary>
    private void LogDeviceDetails()
    {
        try
        {
            var sb = new System.Text.StringBuilder("Gerätedetails:");
            var ctrl = _capture!.VideoDeviceController;
            foreach (var kind in new[] { MediaStreamType.VideoRecord, MediaStreamType.VideoPreview })
            {
                var cur = ctrl.GetMediaStreamProperties(kind) as VideoEncodingProperties;
                var count = ctrl.GetAvailableMediaStreamProperties(kind).Count;
                sb.Append($"\n  {kind}: aktuell {(cur is null ? "-" : $"{cur.Width}x{cur.Height} {cur.Subtype} {cur.FrameRate.Numerator}/{cur.FrameRate.Denominator} Pixel {Par(cur)}")}, {count} Formate");
            }
            foreach (var src in _capture.FrameSources.Values)
                sb.Append($"\n  Quelle {src.Info.Id}: {src.Info.SourceKind}/{src.Info.MediaStreamType}, " +
                          $"{src.SupportedFormats.Count} Formate, aktuell {src.CurrentFormat?.VideoFormat?.Width}x{src.CurrentFormat?.VideoFormat?.Height} {src.CurrentFormat?.Subtype}");
            sb.Append($"\n  Unterstützte Formate (Aufnahme): {string.Join(", ", _formats.Select(f => f.Format.ToString()))}");
            ErrorReporter.Log(null, sb.ToString());
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Gerätedetails lesen");
        }
    }

    internal static string NormalizeSubtype(string s) => s.ToUpperInvariant() switch
    {
        "MJPG" or "MJPEG" => "MJPG",
        var x => x
    };

    public async Task SetVideoFormatAsync(VideoCaptureFormat format)
    {
        await _gate.WaitAsync();
        try
        {
            if (_capture is null) return;
            if (_state is RecordingState.Recording or RecordingState.Paused)
                throw new InvalidOperationException("Das Format kann während der Aufnahme nicht geändert werden.");

            var match = _formats.FirstOrDefault(f => f.Format == format);
            if (match.Props is null) return;

            var ctrl = _capture.VideoDeviceController;
            ErrorReporter.Log(null, $"Format setzen: {format}");
            ErrorReporter.Step($"Kamera: Format setzen {format}");
            await ctrl.SetMediaStreamPropertiesAsync(MediaStreamType.VideoRecord, match.Props);

            // Bei Geräten mit getrenntem Vorschau-Stream die Vorschau möglichst gleich einstellen.
            var preview = ctrl.GetAvailableMediaStreamProperties(MediaStreamType.VideoPreview)
                .OfType<VideoEncodingProperties>()
                .FirstOrDefault(p => p.Width == match.Props.Width && p.Height == match.Props.Height
                                  && p.FrameRate.Numerator * match.Props.FrameRate.Denominator
                                     == match.Props.FrameRate.Numerator * p.FrameRate.Denominator);
            if (preview is not null && ctrl.GetMediaStreamProperties(MediaStreamType.VideoPreview) is not null)
            {
                try { await ctrl.SetMediaStreamPropertiesAsync(MediaStreamType.VideoPreview, preview); }
                catch { /* Vorschau behält ihr Format, Aufnahme ist korrekt eingestellt. */ }
            }

            _currentProps = match.Props;
            WriteCompressorProps(); // Tonverzögerung hängt von der Bildrate ab
            await StopLutPreviewAsync(restartPlayerPreview: false);
            await StartPreviewAsync(); // Vorschau neu verbinden, damit sie das neue Format zeigt.
            await UpdateLutPreviewAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Vorschau

    private Task StartPreviewAsync()
    {
        ErrorReporter.Step("Kamera: Vorschau verbinden");
        StopPreview();

        // In WinUI 3 gibt es kein CaptureElement: Vorschau über MediaFrameSource -> MediaSource -> MediaPlayer.
        var sources = _capture!.FrameSources.Values
            .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            .ToList();
        _previewSource = sources.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                      ?? sources.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoRecord)
                      ?? sources.FirstOrDefault();
        if (_previewSource is null)
            throw new InvalidOperationException("Das Gerät liefert keinen Farbvideostream.");

        // Ein einziger MediaPlayer für die ganze Lebensdauer: das MediaPlayerElement in der UI hält ihn fest.
        // Würde er beim Gerätewechsel verworfen, während die UI ihn noch anzeigt, stürzt die App nativ ab
        // (0xC000027B, nicht per try/catch abfangbar). Deshalb wird nur die Quelle getauscht.
        _previewPlayer ??= new MediaPlayer
        {
            RealTimePlayback = true,
            AutoPlay = true,
            IsMuted = true, // Kein Audio-Monitoring über Lautsprecher (Rückkopplung).
        };
        _previewMediaSource = MediaSource.CreateFromMediaFrameSource(_previewSource);
        _previewPlayer.Source = _previewMediaSource;
        _previewPlayer.Play();
        return Task.CompletedTask;
    }

    /// <summary>Löst die Vorschau vom Gerät, bevor MediaCapture freigegeben wird. Der MediaPlayer selbst bleibt bestehen.</summary>
    private void StopPreview()
    {
        if (_previewPlayer is not null)
        {
            try { _previewPlayer.Pause(); } catch { }
            try { _previewPlayer.Source = null; } catch { }
        }
        try { _previewMediaSource?.Dispose(); } catch { }
        _previewMediaSource = null;
        _previewSource = null;
    }

    // ---------------------------------------------------------------- Codec-Prüfung

    public async Task<string?> CheckSupportAsync(EncodingSettings settings)
    {
        MediaEncodingProfile profile;
        try
        {
            profile = MediaRecorder.App.Services.EncodingProfileFactory.Create(settings);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }

        if (profile.Video is { } v)
        {
            var guid = SubtypeToGuid(v.Subtype);
            if (guid is not null)
            {
                var encoders = await new Windows.Media.Core.CodecQuery()
                    .FindAllAsync(Windows.Media.Core.CodecKind.Video, Windows.Media.Core.CodecCategory.Encoder, guid);
                if (encoders.Count == 0)
                    return v.Subtype.ToUpperInvariant() switch
                    {
                        "HEVC" or "H265" => "Für HEVC fehlt ein Encoder. Mit GPU-Treibern (Intel/NVIDIA/AMD) oder der Erweiterung „HEVC-Videoerweiterungen“ aus dem Store verfügbar.",
                        "AV1" or "AV01" => "Für AV1 fehlt ein Hardware-Encoder (ab Intel Arc, NVIDIA RTX 40, AMD RX 7000).",
                        _ => $"Kein Encoder für {v.Subtype} auf diesem System gefunden."
                    };
            }
        }
        return null;
    }

    private static string? SubtypeToGuid(string subtype) => subtype.ToUpperInvariant() switch
    {
        "H264" => Windows.Media.Core.CodecSubtypes.VideoFormatH264,
        "HEVC" or "H265" => Windows.Media.Core.CodecSubtypes.VideoFormatHevc,
        "AV1" or "AV01" => "{31305641-0000-0010-8000-00AA00389B71}",
        "VP90" or "VP9" => Windows.Media.Core.CodecSubtypes.VideoFormatVP90,
        _ => null // Unkomprimiert o.ä.: keine Prüfung nötig
    };

    // ---------------------------------------------------------------- Aufnahme

    public async Task StartRecordingAsync(string filePath, EncodingSettings settings)
    {
        await _gate.WaitAsync();
        try
        {
            if (_capture is null || _state != RecordingState.Previewing)
                throw new InvalidOperationException("Keine Quelle bereit.");

            var dir = Path.GetDirectoryName(filePath)!;
            Directory.CreateDirectory(dir);
            EnsureFreeSpace(dir);

            var profile = MediaRecorder.App.Services.EncodingProfileFactory.Create(settings);
            ApplySourceDefaults(profile);
            if (!_hasAudio) profile.Audio = null;

            var folder = await StorageFolder.GetFolderFromPathAsync(dir);
            var file = await folder.CreateFileAsync(Path.GetFileName(filePath), CreationCollisionOption.GenerateUniqueName);

            try
            {
                ErrorReporter.Step($"Kamera: Aufnahme vorbereiten ({profile.Video?.Subtype} {profile.Video?.Width}x{profile.Video?.Height}, " +
                                   $"Pixel {Par(profile.Video)} (Quelle {Par(_currentProps)}), " +
                                   $"Ton {(profile.Audio is null ? "nein" : profile.Audio.Subtype)}, " +
                                   $"Tonverzögerung {AudioDelayMs:0.#} ms)");
                _recording = await _capture.PrepareLowLagRecordToStorageFileAsync(profile, file);
                ErrorReporter.Step("Kamera: Aufnahme starten");
                await _recording.StartAsync();
                ErrorReporter.Step("Kamera: Aufnahme läuft");
            }
            catch
            {
                _recording = null;
                try { await file.DeleteAsync(); } catch { }
                throw;
            }

            _currentFile = file.Path;
            _diskTimer = new Timer(_ => _ = CheckDiskAsync(dir), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            SetState(RecordingState.Recording);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wenn Auflösung/FPS nicht explizit gewählt sind (0), wird die Quelle 1:1 übernommen, nie hochskaliert.</summary>
    private void ApplySourceDefaults(MediaEncodingProfile profile)
    {
        if (profile.Video is not { } v || _currentProps is null) return;
        if (v.Width == 0 || v.Height == 0)
        {
            v.Width = _currentProps.Width;
            v.Height = _currentProps.Height;
        }
        if (v.FrameRate.Numerator == 0 || v.FrameRate.Denominator == 0)
        {
            v.FrameRate.Numerator = _currentProps.FrameRate.Numerator;
            v.FrameRate.Denominator = _currentProps.FrameRate.Denominator;
        }
        // Immer quadratische Pixel, auch wenn die Quelle etwas anderes meldet (siehe EnsureSquarePixelsAsync).
        v.PixelAspectRatio.Numerator = 1;
        v.PixelAspectRatio.Denominator = 1;
    }

    /// <summary>
    /// Manche Grabber melden Windows ein falsches Pixel-Seitenverhältnis (z. B. 16:9 statt 1:1). Media Foundation schreibt das
    /// trotz 1:1 im Profil in die Datei, Premiere zeigt sie dann gestaucht. Deshalb wird die fertige Datei nachträglich auf
    /// quadratische Pixel gesetzt (nur Metadaten, kein Neukodieren). Wirft nie.
    /// </summary>
    private static async Task EnsureSquarePixelsAsync(string path)
    {
        try
        {
            ErrorReporter.Step("Aufnahme: Pixel-Seitenverhältnis prüfen");
            var result = await Task.Run(() => PixelAspectFixer.Fix(path));
            ErrorReporter.Log(null, $"{Path.GetFileName(path)}: {result.Details}");
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Pixel-Seitenverhältnis korrigieren");
        }
    }

    private static string Par(VideoEncodingProperties? p) =>
        p is null ? "-" : $"{p.PixelAspectRatio.Numerator}:{p.PixelAspectRatio.Denominator}";

    private void EnsureFreeSpace(string dir)
    {
        var free = FreeMb(dir);
        if (free is not null && free < MinimumFreeSpaceMb)
            throw new IOException($"Zu wenig freier Speicher im Zielordner ({free} MB frei, mindestens {MinimumFreeSpaceMb} MB nötig).");
    }

    private static long? FreeMb(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return null; // Netzlaufwerk: nicht prüfbar
            return new DriveInfo(root).AvailableFreeSpace / (1024 * 1024);
        }
        catch { return null; }
    }

    private async Task CheckDiskAsync(string dir)
    {
        try { await CheckDiskCoreAsync(dir); }
        catch (Exception ex) { ErrorReporter.Log(ex, "Speicherprüfung"); }
    }

    private async Task CheckDiskCoreAsync(string dir)
    {
        var free = FreeMb(dir);
        if (free is null || free >= MinimumFreeSpaceMb / 2 /* während der Aufnahme: halbe Schwelle */) return;
        if (_recording is null) return;
        var path = await StopRecordingAsync();
        if (path is null) return; // schon von anderer Stelle gestoppt
        Faulted?.Invoke(this, new RecordingFault(
            $"Aufnahme automatisch beendet: nur noch {free} MB frei. Die Datei wurde gesichert.", null, path));
    }

    public async Task PauseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_recording is null || _state != RecordingState.Recording) return;
            await _recording.PauseWithResultAsync(MediaCapturePauseBehavior.RetainHardwareResources);
            SetState(RecordingState.Paused);
        }
        finally { _gate.Release(); }
    }

    public async Task ResumeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_recording is null || _state != RecordingState.Paused) return;
            await _recording.ResumeAsync();
            SetState(RecordingState.Recording);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> StopRecordingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await StopInternalAsync(finalizeOnly: false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Muss unter _gate laufen.</summary>
    private async Task<string?> StopInternalAsync(bool finalizeOnly)
    {
        _diskTimer?.Dispose();
        _diskTimer = null;

        if (_recording is null) return null;

        var path = _currentFile;
        SetState(RecordingState.Stopping);
        try
        {
            ErrorReporter.Step("Kamera: Aufnahme beenden");
            await _recording.StopAsync();
        }
        catch { /* Gerät evtl. weg; FinishAsync versucht trotzdem, die Datei abzuschließen. */ }
        try
        {
            await _recording.FinishAsync();
        }
        catch { }
        _recording = null;
        _currentFile = null;

        if (path is not null) await EnsureSquarePixelsAsync(path);

        if (!finalizeOnly)
            SetState(_capture is not null ? RecordingState.Previewing : RecordingState.Idle);
        return path;
    }

    // ---------------------------------------------------------------- Fehler

    private int _failedHandled;

    /// <summary>
    /// Media Foundation meldet einen Gerätefehler (Gerät getrennt, Treiber oder Kameradienst abgestürzt).
    /// Kommt oft mehrfach gleichzeitig aus verschiedenen Threads. Wird nur einmal pro Gerät behandelt, und das
    /// Aufräumen läuft bewusst NICHT im Rückruf-Thread von Media Foundation: MediaCapture im eigenen
    /// Failed-Rückruf freizugeben, kann die App nativ abstürzen lassen.
    /// </summary>
    private void OnCaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs e)
    {
        uint code = 0;
        string message = "";
        try { code = e.Code; message = e.Message?.Trim() ?? ""; } catch { }
        ErrorReporter.Log(null, $"MediaCapture.Failed 0x{code:X8}: {message}");

        if (Interlocked.Exchange(ref _failedHandled, 1) == 1) return; // zweite Meldung zum selben Fehler
        _ = Task.Run(() => HandleCaptureFailedAsync(sender, code, message));
    }

    private async Task HandleCaptureFailedAsync(MediaCapture sender, uint code, string message)
    {
        try
        {
            string? saved = null;
            bool handled = false;
            await _gate.WaitAsync();
            try
            {
                // Inzwischen neu geöffnet (z.B. Rückfall auf ein anderes Format): der alte Fehler betrifft uns nicht mehr.
                if (ReferenceEquals(sender, _capture))
                {
                    saved = await StopInternalAsync(finalizeOnly: true);
                    ErrorReporter.Log(null, "Gerätefehler: Aufnahme gesichert, Gerät wird freigegeben");
                    await ReleaseCaptureAsync();
                    SetState(RecordingState.Faulted);
                    handled = true;
                }
            }
            finally { _gate.Release(); }

            if (!handled) return;
            var msg = code switch
            {
                0xC00D3EA2 or 0x80070490 => "Das Aufnahmegerät wurde getrennt.",
                0xC00DABE4 => "Das Videogerät wird von einer anderen Anwendung belegt.",
                0x800706BE or 0x800706BF or 0x800706BA or 0x80070428 =>
                    "Der Treiber des Videogeräts oder der Windows-Kameradienst ist abgestürzt. Bitte das Gerät neu auswählen " +
                    "oder ein anderes Format wählen.",
                _ => $"Aufnahmefehler: {message} (0x{code:X8})"
            };
            Faulted?.Invoke(this, new RecordingFault(msg, null, saved));
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "MediaCapture.Failed behandeln");
        }
    }

    private async void OnRecordLimitationExceeded(MediaCapture sender)
    {
        try
        {
            var path = await StopRecordingAsync();
            Faulted?.Invoke(this, new RecordingFault(
                "Windows hat die maximale Aufnahmedauer erreicht. Die Datei wurde gesichert.", null, path));
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "RecordLimitationExceeded");
        }
    }

    // ---------------------------------------------------------------- Aufräumen

    private async Task ReleaseCaptureAsync()
    {
        try { await StopLutPreviewAsync(restartPlayerPreview: false); }
        catch (Exception ex) { ErrorReporter.Log(ex, "LUT-Vorschau beenden"); }
        StopPreview();
        if (_capture is not null)
        {
            var capture = _capture;
            _capture = null;
            try { if (_failedHandler is not null) capture.Failed -= _failedHandler; } catch { }
            _failedHandler = null;
            try { capture.RecordLimitationExceeded -= OnRecordLimitationExceeded; } catch { }
            ErrorReporter.Step("Kamera: Gerät freigeben");
            try { capture.Dispose(); }
            catch (Exception ex) { ErrorReporter.Log(ex, "MediaCapture freigeben"); }
            ErrorReporter.Log(null, "Gerät freigegeben");
        }
        ResetEffects();
        _formats.Clear();
        _currentProps = null;
    }

    private void ResetEffects()
    {
        IsLutEffectActive = false;
        LutEffectError = null;
        _lutProps = null;
        _lutAttempted = false;
        IsCompressorActive = false;
        CompressorError = null;
        _compressorProps = null;
        _compressorAttempted = false;
    }

    /// <summary>Gerät freigeben (z.B. für „Formate testen“). Nicht während einer Aufnahme.</summary>
    public async Task CloseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_state is RecordingState.Recording or RecordingState.Paused) return;
            await ReleaseCaptureAsync();
            SetState(RecordingState.Idle);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync(finalizeOnly: true);
            await ReleaseCaptureAsync();
            SetState(RecordingState.Idle);
            // Erst jetzt (App wird beendet) den MediaPlayer selbst freigeben.
            try { _previewPlayer?.Dispose(); } catch { }
            _previewPlayer = null;
        }
        finally { _gate.Release(); }
    }
}
