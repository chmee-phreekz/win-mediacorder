using System;
using System.ComponentModel;
using System.Linq;
using MediaRecorder.Core.Recording;
using MediaRecorder.App.Services;
using MediaRecorder.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace MediaRecorder.App.Views;

public sealed partial class RecordPage : Page
{
    public RecordViewModel ViewModel { get; }
    private readonly Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource _lutSource = new();
    private int _lutFramePending;
    private bool _initialized;
    private bool _fixingProjectName;

    public RecordPage()
    {
        ViewModel = new RecordViewModel(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateRecordButtonColors();
        ViewModel.AudioLevelsChanged += (_, l) => Meter.SetLevels(l.LeftPeakDb, l.RightPeakDb, l.LeftRmsDb, l.RightRmsDb);
        ViewModel.LutPreviewFrame += OnLutPreviewFrame;
        LutPreviewImage.Source = _lutSource;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Die Seite bleibt dauerhaft im Fenster (MainWindow blendet nur um), Loaded kommt also nur einmal.
        AttachPreview();
        if (_initialized) return;
        _initialized = true;
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Aufnahmeseite initialisieren");
        }
    }

    /// <summary>
    /// Vom Hauptfenster beim Seitenwechsel aufgerufen. Die Seite bleibt im visuellen Baum (nur ausgeblendet);
    /// solange sie verborgen ist, ruht die Vorschau, die Aufnahme läuft unverändert weiter.
    /// Der MediaPlayer bleibt dabei immer am MediaPlayerElement, es wird nur pausiert und fortgesetzt.
    /// </summary>
    public void SetActive(bool active)
    {
        try
        {
            if (active)
            {
                AttachPreview();
                _ = ViewModel.ResumePreviewAsync(); // pausierte Live-Vorschau neu aufbauen, sonst bleibt sie schwarz
            }
            else
            {
                _isVisible = false;
                if (!ViewModel.IsLutPreviewActive) ViewModel.PreviewPlayer?.Pause();
                Meter.Reset();
            }
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Seitenwechsel Aufnahme");
        }
    }

    /// <summary>
    /// Wird nur noch beim Schließen des Fensters ausgelöst (die Seite bleibt sonst im Baum). Ein MediaPlayerElement,
    /// das außerhalb des sichtbaren Baums weiter ein Live-Kamerabild rendert, kann nativ abstürzen.
    /// Deshalb wird die Vorschau gelöst (Aufnahme läuft unverändert weiter) und beim Zurückkehren neu verbunden.
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isVisible = false;
        // Den MediaPlayer bewusst NICHT vom MediaPlayerElement lösen: Lösen und erneutes Verbinden
        // war die Ursache des Absturzes beim Zurückwechseln von der Schnittseite.
        try { ViewModel.PreviewPlayer?.Pause(); }
        catch (Exception ex) { ErrorReporter.Log(ex, "Vorschau pausieren"); }
    }

    private bool _isVisible;

    private void AttachPreview()
    {
        _isVisible = true;
        try
        {
            if (!ReferenceEquals(Preview.MediaPlayer, ViewModel.PreviewPlayer))
                Preview.SetMediaPlayer(ViewModel.PreviewPlayer);
            if (ViewModel.PreviewPlayer?.Source is not null && !ViewModel.IsLutPreviewActive)
                ViewModel.PreviewPlayer.Play();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Vorschau verbinden");
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecordViewModel.IsAudioMeterVisible) && !ViewModel.IsAudioMeterVisible)
            Meter.Reset();
        if (e.PropertyName == nameof(RecordViewModel.IsRecording))
            UpdateRecordButtonColors();
        if (e.PropertyName != nameof(RecordViewModel.PreviewPlayer) || !_isVisible) return;
        AttachPreview();
    }

    /// <summary>
    /// Aufnahme-Knopf: gestoppt matt-dunkelblau, in Aufnahme (auch pausiert) sattrot, ohne Blinken.
    /// Die Brushes in RecordButton.Resources werden vom Button-Template direkt verwendet, eine Farbänderung
    /// wirkt deshalb sofort, ohne das Template neu zu laden.
    /// </summary>
    private void UpdateRecordButtonColors()
    {
        try
        {
            bool live = ViewModel.IsRecording;
            SetRecordBrush("AccentButtonBackground", live ? 0xD7101C : 0x1F3550);
            SetRecordBrush("AccentButtonBorderBrush", live ? 0xD7101C : 0x1F3550);
            SetRecordBrush("AccentButtonBackgroundPointerOver", live ? 0xE8323D : 0x294463);
            SetRecordBrush("AccentButtonBorderBrushPointerOver", live ? 0xE8323D : 0x294463);
            SetRecordBrush("AccentButtonBackgroundPressed", live ? 0xB00C16 : 0x182A40);
            SetRecordBrush("AccentButtonBorderBrushPressed", live ? 0xB00C16 : 0x182A40);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Farbe Aufnahme-Knopf");
        }
    }

    private void SetRecordBrush(string key, int rgb)
    {
        if (RecordButton.Resources.TryGetValue(key, out var value) && value is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
            brush.Color = Windows.UI.Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    /// <summary>Zahnrad / „Ändern…“: zum Einstellungs-Tab wechseln (das Hauptfenster schaltet um).</summary>
    public event EventHandler? OpenSettingsRequested;

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>x:Bind-Funktion: Kurzfassung von Format und Codec, z.B. "1920×1080 · 30 fps · MP4 · H264 16 Mbit/s · AAC 192 kbit/s".</summary>
    public string FormatSummary(Core.Devices.VideoCaptureFormat? format, Core.Encoding.ContainerFormat container,
        Core.Encoding.VideoCodec video, double videoMbps, Core.Encoding.AudioCodec audio, double audioKbps)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (format is not null) parts.Add($"{format.Width}×{format.Height} · {format.FrameRate:0.##} fps");
        parts.Add(container.ToString().ToUpperInvariant());
        parts.Add($"{video} {videoMbps:0.#} Mbit/s");
        parts.Add(Core.Encoding.EncodingSettings.IsLossless(audio) ? $"{audio}" : $"{audio} {audioKbps:0} kbit/s");
        return string.Join(" · ", parts);
    }

    /// <summary>x:Bind-Funktion: MediaPlayer-Vorschau ausblenden, solange die LUT-Vorschau läuft.</summary>
    public Visibility InvertVisibility(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Neues LUT-Vorschaubild (Hintergrund-Thread). Ist noch eins in Arbeit, wird dieses verworfen.</summary>
    private void OnLutPreviewFrame(object? sender, Windows.Graphics.Imaging.SoftwareBitmap bmp)
    {
        if (!_isVisible || System.Threading.Interlocked.Exchange(ref _lutFramePending, 1) == 1)
        {
            bmp.Dispose();
            return;
        }
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try { await _lutSource.SetBitmapAsync(bmp); }
                catch (Exception ex) { ErrorReporter.Log(ex, "LUT-Vorschau anzeigen"); }
                finally
                {
                    bmp.Dispose();
                    System.Threading.Interlocked.Exchange(ref _lutFramePending, 0);
                }
            }))
        {
            bmp.Dispose();
            System.Threading.Interlocked.Exchange(ref _lutFramePending, 0);
        }
    }

    private void ErrorBar_Closed(InfoBar sender, object args) => ViewModel.ErrorMessage = null;
    private void InfoBar_Closed(InfoBar sender, object args) => ViewModel.InfoMessage = null;

    /// <summary>Vom MainWindow beim Schließen aufrufen, damit eine laufende Aufnahme sauber finalisiert wird.</summary>
    public System.Threading.Tasks.ValueTask ShutdownAsync() => ViewModel.DisposeAsync();

    /// <summary>
    /// Ungültige Dateinamenzeichen (&lt; &gt; : " / \ | ? * und Steuerzeichen) gar nicht erst annehmen, auch beim Einfügen.
    /// Der Cursor bleibt an der richtigen Stelle, darunter steht, welche Zeichen abgewiesen wurden.
    /// </summary>
    private void ProjectName_TextChanging(TextBox sender, TextBoxTextChangingEventArgs args)
    {
        if (_fixingProjectName) return;
        var text = sender.Text ?? "";
        var invalid = FileNameRules.FindInvalidChars(text);
        if (invalid.Count == 0)
        {
            ViewModel.ProjectNameRejected = null;
            return;
        }

        int caret = Math.Min(sender.SelectionStart, text.Length);
        int removedBeforeCaret = text.Take(caret).Count(FileNameRules.IsInvalidChar);
        _fixingProjectName = true;
        try
        {
            sender.Text = FileNameRules.RemoveInvalidChars(text);
            sender.SelectionStart = Math.Max(0, caret - removedBeforeCaret);
        }
        finally { _fixingProjectName = false; }
        ViewModel.ProjectNameRejected = $"Nicht erlaubt im Dateinamen: {FileNameRules.FormatChars(invalid)}";
    }
}
