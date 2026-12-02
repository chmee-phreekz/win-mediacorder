using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaRecorder.App.Services;
using MediaRecorder.App.Services.Recording;
using MediaRecorder.App.Services.Sharing;
using MediaRecorder.Core.Audio;
using MediaRecorder.Core.Devices;
using MediaRecorder.Core.Encoding;
using MediaRecorder.Core.Recording;
using MediaRecorder.Core.Video;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;

namespace MediaRecorder.App.ViewModels;

public sealed partial class RecordViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly CaptureDeviceInfo NoAudio = new("", "Kein Audio", CaptureDeviceKind.Audio);

    private readonly IRecordingBackend _backend;
    private readonly CaptureDeviceService _devices = new();
    private readonly AudioLevelMonitor _meter = new();
    private AudioLevels _latestLevels;
    private int _levelsPending;
    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueTimer _clock;
    private readonly Stopwatch _elapsed = new();
    private readonly RecordingOptions _options;
    private bool _suppressReinit;
    /// <summary>True, solange der Konstruktor gespeicherte Werte setzt: die partial On…Changed-Methoden reagieren dann nicht.</summary>
    private bool _loading;
    private string? _currentFile;

    public RecordViewModel(DispatcherQueue ui, IRecordingBackend? backend = null)
    {
        _ui = ui;
        _backend = backend ?? new MediaCaptureRecordingBackend();
        _options = RecordingSettingsStore.Load();

        // Gespeicherte Werte übernehmen, ohne die Änderungs-Reaktionen (Speichern, Effekte umbauen ...) auszulösen.
        _loading = true;
        try
        {
            OutputFolder = _options.OutputFolder;
            FileNamePattern = _options.FileNamePattern;
            ProjectName = _options.ProjectName ?? "";
            LoadEncoding(_options.Encoding);
            LoadCompressor(_options.Compressor);
            LutEnabled = _options.Lut?.Enabled ?? false;
            LutPath = _options.Lut?.Path;
            LutAudioDelayFrames = (_options.Lut ?? new LutSettings()).Clamped().AudioDelayFrames;
            CompatibilityMode = _options.CameraCompatibilityMode;
        }
        finally { _loading = false; }
        RecordingsLocation.OutputFolder = OutputFolder;
        RecordingsLocation.CustomFolder = _options.RecordingsFolder;
        RecordingsFolderPath = RecordingsLocation.Folder;
        RecordingsLocation.Changed += (_, _) => OnUi(() =>
        {
            RecordingsFolderPath = RecordingsLocation.Folder;
            OnPropertyChanged(nameof(HasCustomRecordingsFolder));
        });
        if (!ApplyCrashRecovery()) ResetAutoCompatibilityAfterUpdate();
        _backend.CompatibilityMode = CompatibilityMode;
        UpdateCodecLists();

        // Alle Ereignisse kommen aus Hintergrund-Threads: immer auf den UI-Thread wechseln und Fehler abfangen.
        _backend.StateChanged += (_, s) => OnUi(() => State = s);
        _backend.Faulted += (_, f) => OnUi(() => OnFaulted(f));
        _backend.LutPreviewActiveChanged += (_, active) => OnUi(() => IsLutPreviewActive = active);
        _backend.EffectsChanged += (_, _) => OnUi(UpdateCompressorWarning);
        _meter.LevelsAvailable += (_, l) =>
        {
            // Nur den neuesten Wert übergeben; höchstens ein UI-Auftrag gleichzeitig.
            _latestLevels = l;
            if (System.Threading.Interlocked.Exchange(ref _levelsPending, 1) == 1) return;
            _ui.TryEnqueue(() =>
            {
                System.Threading.Interlocked.Exchange(ref _levelsPending, 0);
                try
                {
                    AudioLevelsChanged?.Invoke(this, _latestLevels);
                    GainReductionText = CompressorEnabled ? $"Reduktion {_latestLevels.GainReductionDb:0.0} dB" : "";
                }
                catch (Exception ex) { ErrorReporter.Log(ex, "VU-Meter"); }
            });
        };
        _devices.DevicesChanged += (_, _) => _ui.TryEnqueue(async () =>
        {
            try { await RefreshDevicesAsync(); }
            catch (Exception ex) { ErrorReporter.Log(ex, "Geräteliste aktualisieren"); }
        });
        _devices.DeviceRemoved += (_, id) => OnUi(() =>
        {
            if (id == SelectedVideoDevice?.Id || id == SelectedAudioDevice?.Id)
                ShowError("Ein gewähltes Gerät wurde getrennt.");
        });

        _confirmedFormatKey = _options.VideoFormatKey;
        _stableTimer = _ui.CreateTimer();
        _stableTimer.Interval = TimeSpan.FromSeconds(StableSeconds);
        _stableTimer.IsRepeating = false;
        _stableTimer.Tick += (_, _) => OnDeviceStable();

        _clock = _ui.CreateTimer();
        _clock.Interval = TimeSpan.FromMilliseconds(250);
        _clock.Tick += (_, _) => UpdateClock();
    }

    private void OnUi(Action action) => _ui.TryEnqueue(() =>
    {
        try { action(); }
        catch (Exception ex) { ErrorReporter.Report(ex, "UI-Aktualisierung (Aufnahme)"); }
    });

    // ------------------------------------------------------------ Kompatibilitätsmodus

    /// <summary>Gerät schlicht öffnen wie die Windows-Kamera-App: Standardformat, keine Effekte, keine Pegelanzeige.</summary>
    [ObservableProperty] public partial bool CompatibilityMode { get; set; }

    partial void OnCompatibilityModeChanged(bool value)
    {
        if (_loading) return;
        _backend.CompatibilityMode = value;
        _options.CameraCompatibilityMode = value;
        _options.CameraCompatibilityAutoVersion = null; // von Hand geschaltet: gilt, bis man es wieder ändert
        RecordingSettingsStore.Save(_options);
        ErrorReporter.Log(null, $"Kompatibilitätsmodus {(value ? "an" : "aus")}");
        _holdAutoOpen = false;
        if (!IsRecording) _ = OpenDevicesAsync(useDeviceDefault: value);
    }

    /// <summary>
    /// Ist der vorige Lauf beim Zugriff auf die Kamera abgestürzt, nicht dasselbe noch einmal versuchen:
    /// gespeichertes Format nicht wiederherstellen und den Kompatibilitätsmodus einschalten.
    /// </summary>
    private bool ApplyCrashRecovery()
    {
        var step = ErrorReporter.PreviousCrashStep;
        if (!ErrorReporter.PreviousSessionCrashed || step is null || !step.StartsWith("Kamera:", StringComparison.Ordinal)) return false;
        _confirmedFormatKey = null;
        if (!CompatibilityMode)
        {
            _loading = true;
            CompatibilityMode = true;
            _loading = false;
            _options.CameraCompatibilityMode = true;
            _options.CameraCompatibilityAutoVersion = AppVersion.Display;
            RecordingSettingsStore.Save(_options);
        }
        // Nicht gleich wieder automatisch öffnen: sonst stürzt die App womöglich bei jedem Start sofort ab, bevor man
        // „Formate testen“ erreicht. Geöffnet wird erst auf Wunsch (Geräte neu suchen, Gerät wählen, Formattest).
        _holdAutoOpen = true;
        InfoMessage = $"Die App ist beim letzten Mal beim Zugriff auf die Kamera abgestürzt ({step.Substring(8).Trim()}). " +
                      "Das Gerät wurde deshalb noch nicht geöffnet. Am sichersten: Einstellungen > Video-Input > „Formate testen“, " +
                      "danach bietet die App nur noch funktionierende Formate an. Oder mit „Geräte neu suchen“ im Kompatibilitätsmodus öffnen.";
        ErrorReporter.Log(null, "Meldung Aufnahmeseite: " + InfoMessage);
        return true;
    }

    /// <summary>
    /// Wurde der Kompatibilitätsmodus nach einem Absturz automatisch eingeschaltet und läuft jetzt eine neuere
    /// App-Version, war der Absturz vielleicht schon behoben: einmal wieder normal öffnen. Stürzt es erneut ab,
    /// schaltet <see cref="ApplyCrashRecovery"/> ihn beim nächsten Start wieder ein.
    /// </summary>
    private void ResetAutoCompatibilityAfterUpdate()
    {
        var since = _options.CameraCompatibilityAutoVersion;
        if (!CompatibilityMode || since is null || since == AppVersion.Display) return;
        _loading = true;
        CompatibilityMode = false;
        _loading = false;
        _options.CameraCompatibilityMode = false;
        _options.CameraCompatibilityAutoVersion = null;
        RecordingSettingsStore.Save(_options);
        ErrorReporter.Log(null, $"Kompatibilitätsmodus automatisch aus (eingeschaltet in {since}, jetzt {AppVersion.Display})");
    }

    /// <summary>Kompatibilitätsmodus von Hand ausschalten (Knopf in der Hinweisleiste).</summary>
    [RelayCommand]
    private void DisableCompatibilityMode() => CompatibilityMode = false;

    // ------------------------------------------------------------ Audiopegel

    /// <summary>Neue Pegelwerte für die VU-Anzeige (UI-Thread, ca. 30/s).</summary>
    public event EventHandler<AudioLevels>? AudioLevelsChanged;

    [ObservableProperty] public partial bool IsAudioMeterVisible { get; set; }

    private async Task StartMeterAsync(string? audioId)
    {
        try
        {
            if (CompatibilityMode) { IsAudioMeterVisible = false; return; } // AudioGraph öffnet das Mikrofon ein zweites Mal
            ErrorReporter.Step("Kamera: Pegelanzeige starten");
            await _meter.StartAsync(audioId);
            IsAudioMeterVisible = _meter.IsRunning;
        }
        catch (Exception ex)
        {
            // Pegelanzeige ist Komfort: bei Fehler nur ausblenden, Aufnahme bleibt unberührt.
            IsAudioMeterVisible = false;
            ErrorReporter.Log(ex, "Pegelanzeige starten");
        }
    }

    // ------------------------------------------------------------ Kompressor
    // Attack, Release und Knie sind nur im Code einstellbar: MediaRecorder.Core.Audio.Compressor (Konstanten).

    [ObservableProperty] public partial bool CompressorEnabled { get; set; }
    [ObservableProperty] public partial double CompressorThresholdDb { get; set; } = -18;
    [ObservableProperty] public partial double CompressorRatio { get; set; } = 3;
    /// <summary>Lift: Verstärkung hinter dem Kompressor (wirkt auch bei ausgeschaltetem Kompressor).</summary>
    [ObservableProperty] public partial double CompressorGainDb { get; set; }
    /// <summary>Input-Gain: Verstärkung vor dem Kompressor (wirkt auch bei ausgeschaltetem Kompressor).</summary>
    [ObservableProperty] public partial double InputGainDb { get; set; }
    [ObservableProperty] public partial string GainReductionText { get; set; } = "";
    [ObservableProperty] public partial string? CompressorWarning { get; set; }
    /// <summary>Button „Jetzt registrieren“ zeigen (Effekt nicht registriert, Registrierung möglich).</summary>
    [ObservableProperty] public partial bool CanRegisterCompressor { get; set; }
    [ObservableProperty] public partial bool IsRegisteringCompressor { get; set; }
    [ObservableProperty] public partial bool CanRegisterLut { get; set; }

    [RelayCommand]
    private async Task RegisterCompressorAsync()
    {
        if (IsRegisteringCompressor) return;
        IsRegisteringCompressor = true;
        try
        {
            var error = await EffectRegistration.RequestRegistrationAsync();
            if (error is not null)
            {
                ShowError(error);
                return;
            }
            InfoMessage = "Effekte registriert. Kompressor und LUT wirken ab jetzt auch auf die Aufnahme.";
            if (!IsRecording) await OpenDevicesAsync(); // Effekt neu einbinden
            else ShowError("Der Kompressor wird nach dem Ende der laufenden Aufnahme eingebunden.");
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Kompressor registrieren");
        }
        finally
        {
            IsRegisteringCompressor = false;
            UpdateCompressorWarning();
        }
    }

    public double CompressorMinThreshold => CompressorSettings.MinThresholdDb;
    public double CompressorMaxThreshold => CompressorSettings.MaxThresholdDb;
    public double CompressorMinRatio => CompressorSettings.MinRatio;
    public double CompressorMaxRatio => CompressorSettings.MaxRatio;
    public double CompressorMinGain => CompressorSettings.MinGainDb;
    public double CompressorMaxGain => CompressorSettings.MaxGainDb;
    public double MinInputGain => CompressorSettings.MinInputGainDb;
    public double MaxInputGain => CompressorSettings.MaxInputGainDb;
    public string InputGainText => $"{(InputGainDb >= 0 ? "+" : "")}{InputGainDb:0.0} dB";

    public string ThresholdText => $"{CompressorThresholdDb:0.0} dB";
    public string RatioText => $"{CompressorRatio:0.0} : 1";
    public string GainText => $"{(CompressorGainDb >= 0 ? "+" : "")}{CompressorGainDb:0.0} dB";

    partial void OnCompressorEnabledChanged(bool value) { if (!_loading) ApplyCompressor(); }
    partial void OnCompressorThresholdDbChanged(double value) { OnPropertyChanged(nameof(ThresholdText)); if (!_loading) ApplyCompressor(); }
    partial void OnCompressorRatioChanged(double value) { OnPropertyChanged(nameof(RatioText)); if (!_loading) ApplyCompressor(); }
    partial void OnCompressorGainDbChanged(double value) { OnPropertyChanged(nameof(GainText)); if (!_loading) ApplyCompressor(); }
    partial void OnInputGainDbChanged(double value) { OnPropertyChanged(nameof(InputGainText)); if (!_loading) ApplyCompressor(); }

    [RelayCommand]
    private void ResetGains()
    {
        InputGainDb = 0;
        CompressorGainDb = 0;
    }

    private CompressorSettings BuildCompressorSettings() => new CompressorSettings
    {
        Enabled = CompressorEnabled,
        ThresholdDb = double.IsNaN(CompressorThresholdDb) ? -18 : CompressorThresholdDb,
        Ratio = double.IsNaN(CompressorRatio) ? 3 : CompressorRatio,
        GainDb = double.IsNaN(CompressorGainDb) ? 0 : CompressorGainDb,
        InputGainDb = double.IsNaN(InputGainDb) ? 0 : InputGainDb,
        ApplyGainsWhenBypassed = true,
    }.Clamped();

    /// <summary>Wirkt sofort: auf den Effekt im Aufnahmepfad und auf die Messung für das VU-Meter.</summary>
    private void ApplyCompressor()
    {
        try
        {
            var settings = BuildCompressorSettings();
            _backend.SetCompressor(settings);
            _meter.Compressor.Settings = settings;
            if (!CompressorEnabled) GainReductionText = "";
            UpdateCompressorWarning();
            _options.Compressor = settings;
            RecordingSettingsStore.Save(_options);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Kompressor einstellen");
        }
    }

    private void UpdateCompressorWarning()
    {
        bool hasAudio = !string.IsNullOrEmpty(SelectedAudioDevice?.Id);
        bool notActive = BuildCompressorSettings().IsActive && hasAudio && !_backend.IsCompressorActive && _backend.CompressorError is not null;
        bool registered = EffectRegistration.IsRegisteredForThisInstall();
        CanRegisterCompressor = notActive && !registered;

        // LUT: gleiche Registrierung wie der Kompressor.
        bool lutNotActive = LutEnabled && HasLut && !_backend.IsLutEffectActive && _backend.LutEffectError is not null;
        CanRegisterLut = lutNotActive && !registered;
        LutWarning = !lutNotActive ? null : registered
            ? $"Die LUT wirkt nur in der Vorschau, die Aufnahme bleibt unverändert. ({_backend.LutEffectError})"
            : "Die Effekte müssen einmalig in Windows registriert werden (Adminrechte), damit die LUT auch auf die Aufnahme wirkt. Bis dahin wirkt sie nur in der Vorschau.";
        if (LutWarning is null && hasAudio && _backend.IsAudioDelayMissing && _backend.CompressorError is not null)
            LutWarning = $"Die Tonverzögerung konnte nicht eingebunden werden, der Ton wird unverzögert aufgenommen. ({_backend.CompressorError})";
        UpdateLutAudioDelayText();

        if (!notActive)
        {
            // Effekt war beim Start der Aufnahme nicht nötig und wird währenddessen nicht nachträglich eingebaut.
            CompressorWarning = IsRecording && BuildCompressorSettings().IsActive && hasAudio && !_backend.IsCompressorActive && !CompatibilityMode
                ? "Input-Gain, Kompressor und Lift wirken erst ab der nächsten Aufnahme (die laufende Aufnahme bleibt unbearbeitet)."
                : null;
            return;
        }
        CompressorWarning = registered
            ? "Input-Gain, Kompressor und Lift konnten nicht in die Aufnahme eingebunden werden. Das VU-Meter zeigt das bearbeitete Signal, " +
              $"die Datei wird aber unbearbeitet aufgenommen. ({_backend.CompressorError})"
            : "Der Audioeffekt muss einmalig in Windows registriert werden (Adminrechte), damit Input-Gain, Kompressor und Lift " +
              "auch auf die Aufnahme wirken. Bis dahin zeigt nur das VU-Meter das bearbeitete Signal.";
    }

    private void LoadCompressor(CompressorSettings c)
    {
        var s = (c ?? new CompressorSettings()).Clamped();
        CompressorEnabled = s.Enabled;
        CompressorThresholdDb = s.ThresholdDb;
        CompressorRatio = s.Ratio;
        CompressorGainDb = s.GainDb;
        InputGainDb = s.InputGainDb;
        s = s with { ApplyGainsWhenBypassed = true };
        _backend.SetCompressor(s);
        _meter.Compressor.Settings = s;
    }

    // ------------------------------------------------------------ LUT

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LutName), nameof(HasLut))]
    public partial string? LutPath { get; set; }
    [ObservableProperty] public partial bool LutEnabled { get; set; }
    [ObservableProperty] public partial string? LutWarning { get; set; }
    [ObservableProperty] public partial bool IsLutPreviewActive { get; set; }

    public bool HasLut => !string.IsNullOrEmpty(LutPath);

    /// <summary>Tonverzögerung in Videoframes (0–10), nur wirksam bei eingeschalteter LUT. Double wegen Slider.Value.</summary>
    [ObservableProperty] public partial double LutAudioDelayFrames { get; set; }
    [ObservableProperty] public partial string LutAudioDelayText { get; set; } = "0 Frames";
    public int MaxLutAudioDelayFrames => AudioDelayLine.MaxFrames;

    partial void OnLutAudioDelayFramesChanged(double value)
    {
        UpdateLutAudioDelayText();
        if (_loading) return;
        try
        {
            _backend.SetLutAudioDelay(CurrentLutAudioDelayFrames);
            _options.Lut = new LutSettings { Enabled = LutEnabled, Path = LutPath, AudioDelayFrames = CurrentLutAudioDelayFrames };
            RecordingSettingsStore.Save(_options);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Tonverzögerung einstellen");
        }
    }

    /// <summary>Für x:Bind: Regler nur mit eingeschalteter LUT und nicht während der Aufnahme.</summary>
    public bool CanEditLutAudioDelay(bool lutEnabled, bool hasLut, bool canEditSettings) => lutEnabled && hasLut && canEditSettings;

    private int CurrentLutAudioDelayFrames =>
        double.IsNaN(LutAudioDelayFrames) ? 0 : Math.Clamp((int)Math.Round(LutAudioDelayFrames), 0, AudioDelayLine.MaxFrames);

    /// <summary>„3 Frames · 100 ms“; die Millisekunden folgen der Bildrate des gewählten Formats.</summary>
    private void UpdateLutAudioDelayText()
    {
        int frames = CurrentLutAudioDelayFrames;
        string text = frames == 1 ? "1 Frame" : $"{frames} Frames";
        double fps = SelectedVideoFormat?.FrameRate ?? 0;
        if (frames > 0 && fps > 0) text += $" · {AudioDelayLine.FramesToMs(frames, fps):0} ms";
        LutAudioDelayText = text;
    }

    /// <summary>LUT-Vorschaubild (Hintergrund-Thread); der Empfänger gibt das Bitmap frei.</summary>
    public event EventHandler<Windows.Graphics.Imaging.SoftwareBitmap>? LutPreviewFrame
    {
        add => _backend.LutPreviewFrame += value;
        remove => _backend.LutPreviewFrame -= value;
    }
    public string LutName => HasLut ? System.IO.Path.GetFileName(LutPath!) : "Keine LUT gewählt";

    private bool _suppressLutApply;

    partial void OnLutEnabledChanged(bool value) { if (!_suppressLutApply && !_loading) _ = ApplyLutAsync(); }

    /// <summary>Vorschau nach Seitenwechsel neu verbinden.</summary>
    public async Task ResumePreviewAsync()
    {
        try { await _backend.RefreshPreviewAsync(); }
        catch (Exception ex) { ErrorReporter.Log(ex, "Vorschau fortsetzen"); }
    }

    /// <summary>Von der Page nach Auswahl einer .cube-Datei.</summary>
    public async Task SetLutFileAsync(string path)
    {
        LutPath = path;
        _suppressLutApply = true;
        LutEnabled = true;
        _suppressLutApply = false;
        await ApplyLutAsync();
    }

    [RelayCommand]
    private async Task ClearLutAsync()
    {
        _suppressLutApply = true;
        LutEnabled = false;
        _suppressLutApply = false;
        LutPath = null;
        await ApplyLutAsync();
    }

    private async Task ApplyLutAsync()
    {
        var settings = new LutSettings { Enabled = LutEnabled && HasLut, Path = LutPath, AudioDelayFrames = CurrentLutAudioDelayFrames };
        try
        {
            await _backend.SetLutAsync(settings);
            _options.Lut = new LutSettings { Enabled = LutEnabled, Path = LutPath, AudioDelayFrames = CurrentLutAudioDelayFrames };
            RecordingSettingsStore.Save(_options);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "LUT laden");
            ShowError($"Die LUT „{LutName}“ konnte nicht geladen werden: {ex.Message}");
            _suppressLutApply = true;
            LutEnabled = false;
            _suppressLutApply = false;
            try { await _backend.SetLutAsync(new LutSettings()); } catch { }
        }
        UpdateCompressorWarning();
    }

    // ------------------------------------------------------------ Geräte & Formate

    public ObservableCollection<CaptureDeviceInfo> VideoDevices { get; } = new();
    public ObservableCollection<CaptureDeviceInfo> AudioDevices { get; } = new();
    public ObservableCollection<VideoCaptureFormat> VideoFormats { get; } = new();

    [ObservableProperty] public partial CaptureDeviceInfo? SelectedVideoDevice { get; set; }
    [ObservableProperty] public partial CaptureDeviceInfo? SelectedAudioDevice { get; set; }
    [ObservableProperty] public partial VideoCaptureFormat? SelectedVideoFormat { get; set; }
    [ObservableProperty] public partial MediaPlayer? PreviewPlayer { get; set; }

    partial void OnSelectedVideoDeviceChanged(CaptureDeviceInfo? value)
    {
        ShowSavedFormatTest();
        UpdateFileNamePreview();
        if (_suppressReinit) return;
        _holdAutoOpen = false; // vom Benutzer gewählt
        _ = OpenDevicesAsync();
    }
    partial void OnSelectedAudioDeviceChanged(CaptureDeviceInfo? value) { if (!_suppressReinit) _ = OpenDevicesAsync(); }
    partial void OnSelectedVideoFormatChanged(VideoCaptureFormat? value)
    {
        UpdateLutAudioDelayText(); // ms hängen von der Bildrate ab
        if (!_suppressReinit && value is not null) _ = ApplyFormatByUserAsync(value);
    }

    /// <summary>Formatwechsel durch den Benutzer: nie gleichzeitig mit einem Geräte-Öffnen.</summary>
    private async Task ApplyFormatByUserAsync(VideoCaptureFormat format)
    {
        bool ok;
        await _openGate.WaitAsync();
        try { ok = await ApplyFormatAsync(format, suggestBitrate: true); }
        finally { _openGate.Release(); }

        // Vom Benutzer gewähltes Format hat das Gerät abstürzen lassen: neu öffnen statt schwarzer Vorschau.
        if (!ok && !IsRecording) await RecoverFromFormatFailureAsync(format);
    }

    // ------------------------------------------------------------ Encoding

    public ContainerFormat[] Containers { get; } = Enum.GetValues<ContainerFormat>();
    /// <summary>Nur Codecs, die im gewählten Container möglich sind.</summary>
    public ObservableCollection<VideoCodec> VideoCodecs { get; } = new();
    public ObservableCollection<AudioCodec> AudioCodecs { get; } = new();
    /// <summary>Der Windows-AAC-Encoder kann nur 96/128/160/192 kbit/s, WMA mehr.</summary>
    public ObservableCollection<double> AudioBitrates { get; } = new();

    [ObservableProperty] public partial ContainerFormat Container { get; set; }
    [ObservableProperty] public partial VideoCodec VideoCodec { get; set; }
    [ObservableProperty] public partial AudioCodec AudioCodec { get; set; }
    /// <summary>Video-Bitrate in Mbit/s.</summary>
    [ObservableProperty] public partial double VideoBitrateMbps { get; set; } = 16;
    /// <summary>Audio-Bitrate in kbit/s (bei verlustfreien Codecs ignoriert).</summary>
    [ObservableProperty] public partial double AudioBitrateKbps { get; set; } = 192;
    [ObservableProperty] public partial string? CodecWarning { get; set; }

    // ComboBox.SelectedItem ist object und wird beim Leeren der Liste null.
    // Diese Brücken-Properties ignorieren null statt einen ungültigen Cast zu riskieren.
    public object? ContainerItem { get => Container; set { if (value is ContainerFormat v) Container = v; } }
    public object? VideoCodecItem { get => VideoCodec; set { if (value is VideoCodec v) VideoCodec = v; } }
    public object? AudioCodecItem { get => AudioCodec; set { if (value is AudioCodec v) AudioCodec = v; } }
    public object? AudioBitrateItem { get => AudioBitrateKbps; set { if (value is double v) AudioBitrateKbps = v; } }

    partial void OnAudioBitrateKbpsChanged(double value) { OnPropertyChanged(nameof(AudioBitrateItem)); if (!_loading) UpdateFreeSpace(); }

    partial void OnVideoCodecChanged(VideoCodec value)
    {
        OnPropertyChanged(nameof(VideoCodecItem));
        if (_loading) return;
        _ = ValidateCodecAsync();
    }
    partial void OnAudioCodecChanged(AudioCodec value)
    {
        OnPropertyChanged(nameof(AudioCodecItem));
        if (_loading) return;
        UpdateAudioBitrates();
        OnPropertyChanged(nameof(IsAudioBitrateEditable));
        _ = ValidateCodecAsync();
    }
    partial void OnContainerChanged(ContainerFormat value)
    {
        OnPropertyChanged(nameof(ContainerItem));
        UpdateFileNamePreview();
        if (_loading) return;
        UpdateCodecLists();
        _ = ValidateCodecAsync();
    }
    partial void OnVideoBitrateMbpsChanged(double value)
    {
        if (_loading) return;
        // NumberBox liefert NaN, wenn das Feld geleert wird.
        if (double.IsNaN(value) || value <= 0) { VideoBitrateMbps = 16; return; }
        UpdateFreeSpace();
    }

    public bool IsAudioBitrateEditable => !EncodingSettings.IsLossless(AudioCodec);

    private void UpdateCodecLists()
    {
        var v = EncodingSettings.VideoCodecsFor(Container);
        // Aufnahme bietet in MP4 zusätzlich FLAC/PCM an; ob der MP4-Sink sie schreibt, wird beim Start geprüft.
        var a = Container == ContainerFormat.Mp4
            ? new[] { AudioCodec.Aac, AudioCodec.Flac, AudioCodec.Pcm }
            : EncodingSettings.AudioCodecsFor(Container).ToArray();

        var keepV = VideoCodec; var keepA = AudioCodec;
        VideoCodecs.Clear(); foreach (var c in v) VideoCodecs.Add(c);
        AudioCodecs.Clear(); foreach (var c in a) AudioCodecs.Add(c);
        VideoCodec = v.Contains(keepV) ? keepV : v[0];
        AudioCodec = a.Contains(keepA) ? keepA : a[0];
        // ComboBox verliert beim Clear die Auswahl: neu melden.
        OnPropertyChanged(nameof(VideoCodecItem));
        OnPropertyChanged(nameof(AudioCodecItem));
        UpdateAudioBitrates();
    }

    private void UpdateAudioBitrates()
    {
        double[] rates = AudioCodec == AudioCodec.Aac ? [96, 128, 160, 192] : [128, 160, 192, 256, 320];
        var keep = AudioBitrateKbps;
        AudioBitrates.Clear(); foreach (var r in rates) AudioBitrates.Add(r);
        AudioBitrateKbps = rates.Contains(keep) ? keep : rates.Where(r => r <= keep).DefaultIfEmpty(rates[0]).Max();
        OnPropertyChanged(nameof(AudioBitrateItem));
    }

    // ------------------------------------------------------------ Ausgabe

    [ObservableProperty] public partial string OutputFolder { get; set; }
    [ObservableProperty] public partial string FileNamePattern { get; set; }
    [ObservableProperty] public partial string FreeSpaceText { get; set; } = "";

    /// <summary>Projektname von der Aufnahmeseite, wird Teil des Dateinamens. Leer = nur das Dateinamen-Muster.</summary>
    [ObservableProperty] public partial string ProjectName { get; set; } = "";

    /// <summary>Von der Eingabe abgewiesene Zeichen (setzt die Aufnahmeseite beim Tippen/Einfügen).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectNameMessage))]
    public partial string? ProjectNameRejected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectNameMessage))]
    public partial string? ProjectNameHint { get; set; }

    /// <summary>Sichtbarer Hinweis unter dem Projektnamen (null = alles gültig).</summary>
    public string? ProjectNameMessage => ProjectNameRejected ?? ProjectNameHint;

    /// <summary>So heißt die nächste Aufnahme (Beispiel mit aktueller Uhrzeit).</summary>
    [ObservableProperty] public partial string FileNamePreview { get; set; } = "";

    partial void OnProjectNameChanged(string value)
    {
        ProjectNameHint = FileNameRules.DescribeProjectNameChange(value);
        UpdateFileNamePreview();
        if (_loading) return;
        _options.ProjectName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        RecordingSettingsStore.Save(_options);
    }

    partial void OnFileNamePatternChanged(string value) => UpdateFileNamePreview();

    private void UpdateFileNamePreview()
    {
        try
        {
            var probe = new RecordingOptions { FileNamePattern = FileNamePattern ?? "", ProjectName = ProjectName };
            FileNamePreview = "Datei: " + probe.BuildFileName(SelectedVideoDevice?.Name) + BuildEncodingSettings().FileExtension;
        }
        catch
        {
            FileNamePreview = "";
        }
    }

    partial void OnOutputFolderChanged(string value)
    {
        if (_loading) return;
        UpdateFreeSpace();
        RecordingsLocation.OutputFolder = value; // Recordings-Ordner zieht mit
    }

    // ------------------------------------------------------------ Status

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecording), nameof(IsPaused), nameof(IsBusy), nameof(CanEditSettings), nameof(RecordButtonText), nameof(StateText))]
    [NotifyCanExecuteChangedFor(nameof(ToggleRecordCommand), nameof(PauseCommand))]
    public partial RecordingState State { get; set; } = RecordingState.Idle;

    public bool IsRecording => State is RecordingState.Recording or RecordingState.Paused;
    public bool IsPaused => State == RecordingState.Paused;
    public bool IsBusy => State is RecordingState.Initializing or RecordingState.Stopping;
    public bool CanEditSettings => !IsRecording && !IsBusy && !IsTestingFormats;
    public string RecordButtonText => IsRecording ? "Stopp" : "Aufnahme";

    public string StateText => State switch
    {
        RecordingState.Idle => "Bereit",
        RecordingState.Initializing => "Gerät wird geöffnet …",
        RecordingState.Previewing => "Vorschau",
        RecordingState.Recording => "Aufnahme läuft",
        RecordingState.Paused => "Pausiert",
        RecordingState.Stopping => "Datei wird abgeschlossen …",
        RecordingState.Faulted => "Fehler",
        _ => ""
    };

    [ObservableProperty] public partial string ElapsedText { get; set; } = "00:00:00";
    [ObservableProperty] public partial string FileSizeText { get; set; } = "";
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial string? InfoMessage { get; set; }

    partial void OnStateChanged(RecordingState value)
    {
        if (value == RecordingState.Recording) _elapsed.Start();
        else if (value == RecordingState.Paused) _elapsed.Stop();
        PreviewPlayer = _backend.PreviewPlayer;
    }

    // ------------------------------------------------------------ Lebenszyklus

    public async Task InitializeAsync()
    {
        if (LutEnabled && HasLut) await ApplyLutAsync();
        _devices.StartWatching();
        await RefreshDevicesAsync();
        UpdateFreeSpace();
        await ValidateCodecAsync();
    }

    /// <summary>Nach einem Kamera-Absturz: Gerät erst auf ausdrücklichen Wunsch öffnen.</summary>
    private bool _holdAutoOpen;

    /// <summary>Knopf „Geräte neu suchen“: sucht neu und öffnet das Gerät, auch nach einem Absturz.</summary>
    [RelayCommand]
    private async Task ReloadDevicesAsync()
    {
        _holdAutoOpen = false;
        await RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        try
        {
            var video = await _devices.GetVideoDevicesAsync();
            var audio = await _devices.GetAudioDevicesAsync();

            _suppressReinit = true;
            var prevVideo = SelectedVideoDevice?.Id ?? _options.VideoDeviceId;
            var prevAudio = SelectedAudioDevice?.Id ?? _options.AudioDeviceId;

            VideoDevices.Clear();
            foreach (var d in video) VideoDevices.Add(d);
            AudioDevices.Clear();
            AudioDevices.Add(NoAudio);
            foreach (var d in audio) AudioDevices.Add(d);

            var newVideo = VideoDevices.FirstOrDefault(d => d.Id == prevVideo) ?? VideoDevices.FirstOrDefault();
            var newAudio = prevAudio is null
                ? AudioDevices.FirstOrDefault(d => d.IsDefault) ?? NoAudio
                : AudioDevices.FirstOrDefault(d => d.Id == prevAudio) ?? AudioDevices.FirstOrDefault(d => d.IsDefault) ?? NoAudio;

            bool changed = newVideo?.Id != SelectedVideoDevice?.Id || newAudio.Id != SelectedAudioDevice?.Id;
            SelectedVideoDevice = newVideo;
            SelectedAudioDevice = newAudio;
            _suppressReinit = false;
            _ = ValidateCodecAsync();

            if (VideoDevices.Count == 0)
            {
                ShowError("Kein Videoeingang gefunden. Bitte Kamera oder Grabber anschließen.");
                return;
            }
            // Während einer Aufnahme nie automatisch umschalten.
            if ((changed || State is RecordingState.Idle or RecordingState.Faulted) && !IsRecording)
                await OpenDevicesAsync();
        }
        catch (Exception ex)
        {
            _suppressReinit = false;
            ShowError("Geräte konnten nicht gelesen werden: " + ex.Message);
        }
    }

    private readonly System.Threading.SemaphoreSlim _openGate = new(1, 1);
    private int _openRequest;

    /// <summary>
    /// Öffnet die gewählten Geräte. Schnelle Mehrfachwechsel (z.B. Durchklicken der Audioliste) werden
    /// zusammengefasst: es läuft immer nur ein Öffnen gleichzeitig, und nur der letzte Wunsch wird ausgeführt.
    /// </summary>
    /// <param name="useDeviceDefault">
    /// True: kein Format setzen, das Gerät läuft mit seinem Standardformat. Rückfall, nachdem ein Format den
    /// Treiber oder den Windows-Kameradienst zum Absturz gebracht hat.
    /// </param>
    private Task OpenDevicesAsync(bool useDeviceDefault = false) =>
        OpenDevicesAsync(useDeviceDefault ? OpenMode.DeviceDefault : OpenMode.Normal);

    private enum OpenMode { Normal, DeviceDefault, Safe }

    private async Task OpenDevicesAsync(OpenMode mode)
    {
        if (_holdAutoOpen)
        {
            ErrorReporter.Log(null, "Gerät nach Absturz nicht automatisch geöffnet");
            return;
        }
        if (CompatibilityMode && mode == OpenMode.Normal) mode = OpenMode.DeviceDefault;
        bool useDeviceDefault = mode != OpenMode.Normal;
        var request = System.Threading.Interlocked.Increment(ref _openRequest);
        VideoCaptureFormat? failedFormat = null;
        await _openGate.WaitAsync();
        try
        {
            if (request != _openRequest) return; // inzwischen neuer Wunsch
            if (SelectedVideoDevice is null || IsRecording || IsTestingFormats) return;
            ErrorMessage = null;
            _stableTimer.Stop();
            _appliedFormat = null;

            var videoId = SelectedVideoDevice.Id;
            var audioId = string.IsNullOrEmpty(SelectedAudioDevice?.Id) ? null : SelectedAudioDevice!.Id;
            await _meter.StopAsync();
            try
            {
                await _backend.InitializeAsync(videoId, audioId);
                await StartMeterAsync(audioId);
            }
            catch (Exception audioEx) when (audioId is not null)
            {
                // Audio-Gerät lässt sich nicht zusammen mit dem Video öffnen: Vorschau ohne Ton weiter ermöglichen.
                ErrorReporter.Log(audioEx, $"Audio-Gerät '{SelectedAudioDevice?.Name}' konnte nicht geöffnet werden");
                IsAudioMeterVisible = false;
                await _backend.InitializeAsync(videoId, null);
                ShowError($"Das Audiogerät „{SelectedAudioDevice?.Name}“ konnte nicht geöffnet werden ({audioEx.Message}). " +
                          "Vorschau läuft ohne Ton, bitte ein anderes Audiogerät wählen.");
            }

            _suppressReinit = true;
            VideoFormats.Clear();
            // Ist das Gerät mit „Formate testen“ geprüft, nur die Formate anbieten, die dort funktioniert haben.
            var tested = TestedFormatsFor(videoId);
            foreach (var f in _backend.SupportedFormats)
                if (tested is null || tested.Working.Contains(VideoFormatKey.For(f))) VideoFormats.Add(f);
            if (tested is not null && VideoFormats.Count == 0)
            {
                ErrorReporter.Log(null, "Testergebnis passt nicht zu den gemeldeten Formaten, alle Formate angeboten");
                foreach (var f in _backend.SupportedFormats) VideoFormats.Add(f);
                tested = null;
            }
            var deviceDefault = _backend.CurrentFormat;
            var wanted = mode switch
            {
                OpenMode.DeviceDefault => deviceDefault,
                OpenMode.Safe => SafeFormat() ?? deviceDefault,
                _ => VideoFormats.FirstOrDefault(f => VideoFormatKey.For(f) == _confirmedFormatKey && !IsBadFormat(f))
                     ?? BestDefaultFormat(),
            };
            if (mode == OpenMode.Safe && wanted != deviceDefault) useDeviceDefault = false;
            // Getestetes Gerät: nie in einem Standardformat laufen lassen, das im Test durchgefallen ist.
            if (tested is not null && (wanted is null || !VideoFormats.Contains(wanted)))
            {
                wanted = BestDefaultFormat();
                useDeviceDefault = wanted is null || wanted == deviceDefault;
            }
            SelectedVideoFormat = wanted;
            _suppressReinit = false;

            // Gespeichertes Format: gespeicherte Bitrate behalten; sonst passende Bitrate vorschlagen.
            bool restored = wanted is not null && VideoFormatKey.For(wanted) == _confirmedFormatKey;
            if (useDeviceDefault)
            {
                if (wanted is not null && !restored) SuggestBitrate(wanted);
            }
            else if (wanted is not null && wanted != deviceDefault)
            {
                if (await ApplyFormatAsync(wanted, suggestBitrate: !restored))
                    _appliedFormat = wanted;
                else
                    failedFormat = wanted;
            }
            else if (wanted is not null && !restored)
            {
                SuggestBitrate(wanted); // Gerät läuft schon in diesem Format, nichts umzustellen
            }
            PreviewPlayer = _backend.PreviewPlayer;
            UpdateCompressorWarning();
            if (failedFormat is null)
            {
                SaveOptions();
                if (State == RecordingState.Previewing) _stableTimer.Start(); // Format gilt erst nach 10 s ohne Fehler als gut
            }
        }
        catch (Exception ex)
        {
            _suppressReinit = false;
            ErrorReporter.Log(ex, "Geräte öffnen");
            ShowError("Gerät konnte nicht geöffnet werden: " + Describe(ex));
        }
        finally
        {
            _openGate.Release();
        }

        if (failedFormat is not null && !useDeviceDefault)
            await RecoverFromFormatFailureAsync(failedFormat);
    }

    // ------------------------------------------------------------ Formate testen (Einstellungen)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSettings), nameof(CanTestFormats))]
    public partial bool IsTestingFormats { get; set; }
    [ObservableProperty] public partial double FormatTestProgress { get; set; }
    [ObservableProperty] public partial bool IsFormatTestIndeterminate { get; set; }
    [ObservableProperty] public partial string? FormatTestStatus { get; set; }
    [ObservableProperty] public partial bool HasFormatTest { get; set; }
    /// <summary>Eine Zeile pro getestetem Format („✓ 1920×1080 @ 60 fps (NV12): ok, 59.9 fps gemessen“).</summary>
    public ObservableCollection<string> FormatTestLines { get; } = new();
    public bool CanTestFormats => !IsTestingFormats;
    private System.Threading.CancellationTokenSource? _formatTestCts;

    private VideoFormatTestResult? TestedFormatsFor(string? deviceId) =>
        deviceId is not null && _options.TestedVideoFormats.TryGetValue(deviceId, out var r) && r.IsUsable ? r : null;

    /// <summary>
    /// Jedes Format des gewählten Geräts einzeln in einem eigenen Prozess ausprobieren (Bilder empfangen, Bildrate
    /// messen, kurze Testaufnahme). Danach werden nur noch die funktionierenden Formate angeboten.
    /// </summary>
    [RelayCommand]
    private async Task TestVideoFormatsAsync()
    {
        if (IsTestingFormats) return;
        if (IsRecording) { ShowError("Formate können nicht während einer Aufnahme getestet werden."); return; }
        var device = SelectedVideoDevice;
        if (device is null) { ShowError("Kein Videogerät gewählt."); return; }

        ErrorMessage = null;
        IsTestingFormats = true;
        FormatTestLines.Clear();
        FormatTestProgress = 0;
        IsFormatTestIndeterminate = true;
        FormatTestStatus = "Gerät wird freigegeben …";
        _formatTestCts = new System.Threading.CancellationTokenSource();
        ErrorReporter.Step("Formattest: " + device.Name);
        try
        {
            _stableTimer.Stop();
            await _meter.StopAsync();
            IsAudioMeterVisible = false;
            await _openGate.WaitAsync();
            try { await _backend.CloseAsync(); }
            finally { _openGate.Release(); }
            PreviewPlayer = null;

            var progress = new Progress<FormatProbe.Progress>(p =>
            {
                IsFormatTestIndeterminate = p.Total == 0;
                FormatTestProgress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                FormatTestStatus = p.Total == 0 ? p.Line : $"{p.Done} von {p.Total} getestet. {(p.Line.StartsWith("Teste") ? p.Line : "")}".Trim();
                if (p.Line.StartsWith('✓') || p.Line.StartsWith('✗')) FormatTestLines.Add(p.Line);
            });
            var result = await FormatProbe.TestAsync(device.Id, progress, _formatTestCts.Token);
            bool cancelled = _formatTestCts.IsCancellationRequested;
            foreach (var line in result.Details.Where(l => !FormatTestLines.Contains(l))) FormatTestLines.Add(line);
            int total = result.Working.Count + result.Failed.Count;

            if (cancelled)
                FormatTestStatus = "Abgebrochen. Das bisherige Testergebnis bleibt unverändert.";
            else if (total == 0)
                FormatTestStatus = "Das Gerät ließ sich im Test nicht öffnen. Bitte Protokoll schicken.";
            else
            {
                _options.TestedVideoFormats[device.Id] = result;
                if (_confirmedFormatKey is not null && !result.Working.Contains(_confirmedFormatKey)) _confirmedFormatKey = null;
                RecordingSettingsStore.Save(_options);
                FormatTestStatus = result.IsUsable
                    ? $"{result.Working.Count} von {total} Formaten funktionieren. Nur diese werden ab jetzt angeboten."
                    : $"Keines der {total} Formate hat funktioniert. Es werden weiter alle Formate angeboten; bitte Protokoll schicken.";
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Formate testen");
            FormatTestStatus = "Test fehlgeschlagen: " + Describe(ex);
        }
        finally
        {
            _formatTestCts.Dispose();
            _formatTestCts = null;
            IsFormatTestIndeterminate = false;
            FormatTestProgress = 0;
            IsTestingFormats = false;
            HasFormatTest = _options.TestedVideoFormats.ContainsKey(device.Id);
        }
        _holdAutoOpen = false;
        await OpenDevicesAsync();
    }

    [RelayCommand]
    private void CancelFormatTest() => _formatTestCts?.Cancel();

    /// <summary>Testergebnis des gewählten Geräts verwerfen: wieder alle Formate anbieten.</summary>
    [RelayCommand]
    private async Task ClearFormatTestAsync()
    {
        var id = SelectedVideoDevice?.Id;
        if (id is null || IsTestingFormats || !_options.TestedVideoFormats.Remove(id)) return;
        RecordingSettingsStore.Save(_options);
        ErrorReporter.Log(null, "Formattest verworfen: " + id);
        ShowSavedFormatTest();
        if (!IsRecording) await OpenDevicesAsync();
    }

    /// <summary>Gespeichertes Testergebnis des gewählten Geräts in der Einstellungsseite zeigen.</summary>
    private void ShowSavedFormatTest()
    {
        if (IsTestingFormats) return;
        FormatTestLines.Clear();
        var id = SelectedVideoDevice?.Id;
        if (id is not null && _options.TestedVideoFormats.TryGetValue(id, out var r))
        {
            foreach (var line in r.Details) FormatTestLines.Add(line);
            HasFormatTest = true;
            FormatTestStatus = $"Getestet am {r.TestedAt:dd.MM.yyyy HH:mm}: {r.Working.Count} von {r.Working.Count + r.Failed.Count} Formaten funktionieren" +
                               (r.IsUsable ? ", nur diese werden angeboten." : ".");
        }
        else
        {
            HasFormatTest = false;
            FormatTestStatus = "Noch nicht getestet. Der Test probiert jedes Format einzeln aus (ca. 10 s pro Format); " +
                               "danach werden nur die funktionierenden angeboten.";
        }
    }

    // ------------------------------------------------------------ Rückfall bei Formatfehlern

    /// <summary>Formate, die in dieser Sitzung das Gerät zum Absturz gebracht haben; werden nicht mehr automatisch gewählt.</summary>
    private readonly HashSet<string> _badFormats = new();
    private bool _recovering;
    private string? _lastFormatError;

    private bool IsBadFormat(VideoCaptureFormat f) =>
        _badFormats.Contains(VideoFormatKey.For(f)) || _options.BadVideoFormats.Contains(BadKey(f));

    private string BadKey(VideoCaptureFormat f) => $"{SelectedVideoDevice?.Id}|{VideoFormatKey.For(f)}";

    /// <summary>Format merken, das das Gerät abstürzen ließ: in dieser Sitzung und dauerhaft für dieses Gerät.</summary>
    private void MarkBadFormat(VideoCaptureFormat f)
    {
        var key = VideoFormatKey.For(f);
        _badFormats.Add(key);
        if (!_options.BadVideoFormats.Contains(BadKey(f))) _options.BadVideoFormats.Add(BadKey(f));
        if (_confirmedFormatKey == key) _confirmedFormatKey = null;
        ErrorReporter.Log(null, $"Format als untauglich gemerkt: {f} ({SelectedVideoDevice?.Name})");
        RecordingSettingsStore.Save(_options);
    }

    // ------------------------------------------------------------ Stabilität und automatische Wiederherstellung

    private const int StableSeconds = 10;
    private readonly DispatcherQueueTimer _stableTimer;
    /// <summary>Format, das mindestens 10 s ohne Gerätefehler lief. Nur dieses wird gespeichert und beim Start wiederhergestellt.</summary>
    private string? _confirmedFormatKey;
    /// <summary>Format, das beim letzten Öffnen ausdrücklich gesetzt wurde (null = Standardformat des Geräts).</summary>
    private VideoCaptureFormat? _appliedFormat;
    private int _faultsInARow;

    private void OnDeviceStable()
    {
        if (State is not (RecordingState.Previewing or RecordingState.Recording or RecordingState.Paused)) return;
        _faultsInARow = 0;
        _confirmedFormatKey = SelectedVideoFormat is null ? null : VideoFormatKey.For(SelectedVideoFormat);
        ErrorReporter.Log(null, $"Gerät läuft stabil mit {SelectedVideoFormat}");
        SaveOptions();
    }

    /// <summary>
    /// Das Gerät ist außerhalb einer Aufnahme ausgefallen (Treiber oder Kameradienst). Stufenweise neu öffnen:
    /// erst mit dem Standardformat des Geräts, dann mit einem sparsamen Format, danach aufgeben und das klar sagen.
    /// </summary>
    private async Task RecoverAfterFaultAsync(string reason)
    {
        bool early = _stableTimer.IsRunning;
        _stableTimer.Stop();
        if (early && _appliedFormat is not null) MarkBadFormat(_appliedFormat);
        _faultsInARow++;

        if (_faultsInARow > 2)
        {
            ShowError(reason + "\nDas Gerät läuft auf diesem Rechner nicht stabil. Bitte ein anderes Format, einen anderen " +
                      "USB-Anschluss oder ein anderes Gerät wählen und dann „Geräte aktualisieren“.");
            return;
        }

        var mode = _faultsInARow == 1 && _appliedFormat is not null ? OpenMode.DeviceDefault : OpenMode.Safe;
        ErrorReporter.Log(null, $"Gerätefehler, öffne neu ({mode}, Versuch {_faultsInARow})");
        _recovering = true;
        try { await OpenDevicesAsync(mode); }
        finally { _recovering = false; }

        if (State == RecordingState.Previewing)
        {
            ErrorMessage = null;
            InfoMessage = $"{reason}\nDas Gerät wurde neu geöffnet, jetzt mit {SelectedVideoFormat?.ToString() ?? "dem Standardformat"}.";
            ErrorReporter.Log(null, "Meldung Aufnahmeseite: " + InfoMessage);
        }
        else
        {
            ShowError(reason);
        }
    }

    /// <summary>Sparsames Format für den Rückfall: bis 1280 Pixel Breite, 25–30 fps; sonst das kleinste.</summary>
    private VideoCaptureFormat? SafeFormat() =>
        VideoFormats.Where(f => !IsBadFormat(f) && f.Width <= 1280 && f.FrameRate >= 24.9 && f.FrameRate <= 30.5)
                    .OrderByDescending(f => f.Width * f.Height)
                    .ThenBy(f => f.IsCompressed)
                    .FirstOrDefault()
        ?? VideoFormats.Where(f => !IsBadFormat(f))
                       .OrderBy(f => f.Width * f.Height * f.FrameRate)
                       .FirstOrDefault();

    /// <summary>Fehlertext, der nie leer ist (COMException aus dem Kameradienst hat oft keine Meldung).</summary>
    private static string Describe(Exception ex)
    {
        var msg = ex.Message?.Trim();
        uint hr = (uint)ex.HResult;
        string? known = hr switch
        {
            0x80070428 => "Der Windows-Kameradienst hat einen internen Fehler gemeldet",
            0x800706BE or 0x800706BF or 0x800706BA => "Der Treiber des Videogeräts oder der Windows-Kameradienst ist abgestürzt",
            0xC00D3704 or 0xC00DABE4 => "Das Videogerät wird von einer anderen Anwendung verwendet",
            _ => null,
        };
        if (string.IsNullOrEmpty(msg)) return $"{known ?? "Unbekannter Fehler"} (0x{hr:X8})";
        return known is null ? msg : $"{known} (0x{hr:X8})";
    }

    /// <summary>
    /// Ein Format ließ sich nicht setzen. Das Gerät wird mit seinem Standardformat neu geöffnet, damit die Vorschau
    /// wieder läuft, statt dass die Seite mit einem toten Gerät stehen bleibt.
    /// </summary>
    private async Task RecoverFromFormatFailureAsync(VideoCaptureFormat failed)
    {
        MarkBadFormat(failed);
        ErrorReporter.Log(null, $"Format {failed} fehlgeschlagen, Gerät wird mit Standardformat neu geöffnet");
        _recovering = true;
        try
        {
            await OpenDevicesAsync(useDeviceDefault: true);
        }
        finally
        {
            _recovering = false;
        }
        if (State == RecordingState.Previewing)
        {
            ErrorMessage = null;
            InfoMessage = $"Das Format {failed} hat mit diesem Gerät nicht funktioniert ({_lastFormatError}). Es wird nicht mehr automatisch gewählt. " +
                          $"Zurück auf das Standardformat {SelectedVideoFormat?.ToString() ?? "des Geräts"}.";
            ErrorReporter.Log(null, "Meldung Aufnahmeseite: " + InfoMessage);
        }
    }

    /// <summary>Höchste Auflösung bis 4K mit mindestens 25 fps, unkomprimiert bevorzugt.</summary>
    private VideoCaptureFormat? BestDefaultFormat() =>
        VideoFormats.Where(f => f.FrameRate >= 24.9 && f.Width <= 3840 && !IsBadFormat(f))
                    .OrderByDescending(f => f.Width * f.Height)
                    .ThenByDescending(f => f.FrameRate)
                    .ThenBy(f => f.IsCompressed)
                    .FirstOrDefault()
        ?? VideoFormats.FirstOrDefault();

    /// <returns>False, wenn das Format nicht gesetzt werden konnte.</returns>
    private async Task<bool> ApplyFormatAsync(VideoCaptureFormat format, bool suggestBitrate)
    {
        try
        {
            await _backend.SetVideoFormatAsync(format);
            PreviewPlayer = _backend.PreviewPlayer;
            if (suggestBitrate) SuggestBitrate(format);
            SaveOptions();
            return true;
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, $"Format setzen: {format}");
            _lastFormatError = Describe(ex);
            ShowError("Format konnte nicht gesetzt werden: " + _lastFormatError);
            return false;
        }
    }

    /// <summary>Schlägt eine Bitrate passend zu Auflösung, FPS und Codec vor (Bits pro Pixel).</summary>
    private void SuggestBitrate(VideoCaptureFormat f)
    {
        // Grob: Bits pro Pixel für sehr gute Qualität bei Live-Material.
        double bpp = VideoCodec switch { VideoCodec.H264 => 0.10, VideoCodec.Hevc => 0.06, _ => 0.12 };
        var mbps = f.Width * f.Height * f.FrameRate * bpp / 1_000_000;
        VideoBitrateMbps = Math.Clamp(Math.Round(mbps), 2, 200);
    }

    private async Task ValidateCodecAsync()
    {
        try
        {
            var settings = BuildEncodingSettings();
            CodecWarning = settings.Validate().FirstOrDefault() ?? await _backend.CheckSupportAsync(settings);
        }
        catch (Exception ex)
        {
            CodecWarning = "Codec-Prüfung fehlgeschlagen: " + ex.Message;
        }
    }

    // ------------------------------------------------------------ Befehle

    private bool CanToggleRecord() => !IsBusy && (IsRecording || State == RecordingState.Previewing);

    [RelayCommand(CanExecute = nameof(CanToggleRecord))]
    private async Task ToggleRecordAsync()
    {
        if (IsRecording) await StopAsync();
        else await StartAsync();
    }

    private async Task StartAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        var settings = BuildEncodingSettings();
        var problem = settings.Validate().FirstOrDefault() ?? await _backend.CheckSupportAsync(settings);
        if (problem is not null) { ShowError(problem); return; }

        // Nie ohne Ton aufnehmen, wenn ein Audiogerät gewählt ist.
        bool wantsAudio = !string.IsNullOrEmpty(SelectedAudioDevice?.Id);
        if (wantsAudio && !_backend.HasAudio)
        {
            ShowError($"Aufnahme nicht gestartet: Der Ton von „{SelectedAudioDevice?.Name}“ ist gerade nicht verfügbar. " +
                      "Bitte das Audiogerät neu wählen oder „Kein Ton“ einstellen, wenn ohne Ton aufgenommen werden soll.");
            return;
        }
        if (wantsAudio && BuildCompressorSettings().IsActive && !_backend.IsCompressorActive)
            InfoMessage = "Aufnahme läuft ohne Input-Gain, Kompressor und Lift: Der Ton wird unbearbeitet aufgenommen.";

        try
        {
            SaveOptions();
            _currentFile = _options.BuildFilePath(settings.FileExtension, SelectedVideoDevice?.Name);
            if (_backend is MediaCaptureRecordingBackend mc) mc.MinimumFreeSpaceMb = _options.MinimumFreeSpaceMb;

            await _backend.StartRecordingAsync(_currentFile, settings);
            _elapsed.Reset();
            _elapsed.Start();
            _clock.Start();
        }
        catch (Exception ex)
        {
            ShowError("Aufnahme konnte nicht gestartet werden: " + ex.Message);
        }
    }

    private async Task StopAsync()
    {
        var path = await _backend.StopRecordingAsync();
        _clock.Stop();
        _elapsed.Stop();
        UpdateClock();
        if (path is not null) InfoMessage = $"Gespeichert: {path}";
        UpdateFreeSpace();
        // Während der Aufnahme eingeschaltete Gains/Kompressor jetzt einbinden (nie während der Aufnahme umbauen).
        _backend.SetCompressor(BuildCompressorSettings());
        UpdateCompressorWarning();
    }

    private bool CanPause() => IsRecording;

    [RelayCommand(CanExecute = nameof(CanPause))]
    private async Task PauseAsync()
    {
        try
        {
            if (IsPaused) await _backend.ResumeAsync();
            else await _backend.PauseAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        try
        {
            Directory.CreateDirectory(OutputFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{OutputFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>Von der Page aufgerufen, nachdem der FolderPicker einen Ordner geliefert hat.</summary>
    public void SetOutputFolder(string path)
    {
        OutputFolder = path;
        SaveOptions();
    }

    // ------------------------------------------------------------ Ordner der fertigen Recordings

    /// <summary>Tatsächlich genutzter Ordner der fertigen Schnitte (eigener oder „Recordings“ im Aufnahmeordner).</summary>
    [ObservableProperty] public partial string RecordingsFolderPath { get; set; } = "";

    public bool HasCustomRecordingsFolder => RecordingsLocation.CustomFolder is not null;

    /// <summary>Eigenen Ordner für die fertigen Schnitte setzen (Einstellungen).</summary>
    public void SetRecordingsFolder(string path)
    {
        _options.RecordingsFolder = path;
        RecordingsLocation.CustomFolder = path;
        SaveOptions();
    }

    /// <summary>Zurück zum Standard: Unterordner „Recordings“ im Aufnahmeordner.</summary>
    [RelayCommand]
    private void ResetRecordingsFolder()
    {
        _options.RecordingsFolder = null;
        RecordingsLocation.CustomFolder = null;
        SaveOptions();
    }

    [RelayCommand]
    private void OpenRecordingsFolder()
    {
        try
        {
            var folder = RecordingsLocation.EnsureFolder();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // ------------------------------------------------------------ Hilfen

    private void OnFaulted(RecordingFault f)
    {
        _clock.Stop();
        _elapsed.Stop();
        if (_recovering && f.SavedFilePath is null)
        {
            // Gerät wird ohnehin gerade mit dem Standardformat neu geöffnet, die Meldung dazu folgt danach.
            ErrorReporter.Log(null, "Gerätefehler während des Rückfalls: " + f.Message);
            return;
        }
        PreviewPlayer = _backend.PreviewPlayer;
        UpdateFreeSpace();
        if (f.SavedFilePath is null && !IsRecording)
        {
            // Ausfall in der Vorschau: automatisch wieder herstellen statt mit totem Gerät stehen zu bleiben.
            _ = RecoverAfterFaultAsync(f.Message);
            return;
        }
        ShowError(f.Message + (f.SavedFilePath is not null ? $"\nGesichert: {f.SavedFilePath}" : ""));
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        ErrorReporter.Log(null, "Meldung Aufnahmeseite: " + message);
    }

    private void UpdateClock()
    {
        var t = _elapsed.Elapsed;
        ElapsedText = $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        try
        {
            if (_currentFile is not null && File.Exists(_currentFile))
                FileSizeText = FormatBytes(new FileInfo(_currentFile).Length);
        }
        catch { }
        if (t.Seconds % 10 == 0) UpdateFreeSpace();
    }

    private void UpdateFreeSpace()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(OutputFolder));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) { FreeSpaceText = ""; return; }
            var drive = new DriveInfo(root);
            var bytesPerSec = (VideoBitrateMbps * 1_000_000 + AudioBitrateKbps * 1000) / 8;
            var minutes = bytesPerSec > 0 ? drive.AvailableFreeSpace / bytesPerSec / 60 : 0;
            FreeSpaceText = $"{FormatBytes(drive.AvailableFreeSpace)} frei, reicht für ca. {FormatDuration(minutes)}";
        }
        catch { FreeSpaceText = ""; }
    }

    private static string FormatDuration(double minutes) =>
        minutes >= 120 ? $"{minutes / 60:0} Std." : $"{minutes:0} Min.";

    private static string FormatBytes(long b) => b switch
    {
        >= 1L << 40 => $"{b / (double)(1L << 40):0.0} TB",
        >= 1L << 30 => $"{b / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0} MB",
        _ => $"{b / 1024.0:0} KB"
    };

    // Einzige Stelle, die die Seite auf die gemeinsamen EncodingSettings abbildet.
    private EncodingSettings BuildEncodingSettings() => new()
    {
        Container = Container,
        VideoCodec = VideoCodec,
        AudioCodec = AudioCodec,
        VideoBitrateKbps = (int)Math.Round(VideoBitrateMbps * 1000),
        AudioBitrateKbps = (int)Math.Round(AudioBitrateKbps),
        IncludeVideo = true,
        IncludeAudio = !string.IsNullOrEmpty(SelectedAudioDevice?.Id),
        // Auflösung und FPS: 0 = 1:1 von der Quelle übernehmen.
        Width = 0,
        Height = 0,
        FrameRate = 0,
    };

    private void LoadEncoding(EncodingSettings e)
    {
        Container = e.Container;
        VideoCodec = e.VideoCodec;
        AudioCodec = e.AudioCodec;
        if (e.VideoBitrateKbps > 0) VideoBitrateMbps = e.VideoBitrateKbps / 1000.0;
        if (e.AudioBitrateKbps > 0) AudioBitrateKbps = e.AudioBitrateKbps;
    }

    private void SaveOptions()
    {
        _options.VideoDeviceId = SelectedVideoDevice?.Id;
        _options.AudioDeviceId = SelectedAudioDevice?.Id;
        // Nur ein Format speichern, das schon 10 s stabil lief: ein Format, das das Gerät abstürzen lässt,
        // darf beim nächsten Start nicht wiederkommen.
        _options.VideoFormatKey = _confirmedFormatKey;
        _options.Encoding = BuildEncodingSettings();
        _options.Compressor = BuildCompressorSettings();
        _options.OutputFolder = OutputFolder;
        _options.FileNamePattern = FileNamePattern;
        _options.ProjectName = string.IsNullOrWhiteSpace(ProjectName) ? null : ProjectName.Trim();
        RecordingSettingsStore.Save(_options);
    }

    public async ValueTask DisposeAsync()
    {
        _clock.Stop();
        if (IsRecording) await StopAsync();
        SaveOptions();
        _devices.Dispose();
        await _meter.DisposeAsync();
        await _backend.DisposeAsync();
    }
}
