using System;
using MediaRecorder.App.Services;
using MediaRecorder.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace MediaRecorder.App.Views;

/// <summary>
/// Einstellungs-Tab (Zahnrad): App-Info, Video- und Audio-Input samt RT-Plugins (LUT, Kompressor mit Input-Gain/Lift),
/// Aufnahmeformat, Speicherorte und Webserver. Nutzt dieselben ViewModels wie Aufnahme- und Recordings-Seite,
/// jede Änderung wirkt also sofort dort und wird wie bisher gespeichert.
/// </summary>
public sealed partial class SettingsPage : Page
{
    public RecordViewModel Record { get; }
    public RecordingsViewModel Sharing { get; }
    /// <summary>Bild-Schnellzugriff der Schnittseite (Ordner, Aktualisieren).</summary>
    public QuickImagesViewModel QuickImages { get; }

    public string VersionText => $"{AppVersion.Name} v{AppVersion.SubVersion}".Trim();
    public string VersionLongText => $"{AppVersion.Letter} „{AppVersion.Name}“ {AppVersion.SubVersion}";
    public string BuildDateText => AppVersion.BuildDate;
    public string AuthorText => AppVersion.Author;

    public SettingsPage(RecordViewModel record, RecordingsViewModel sharing, QuickImagesViewModel quickImages)
    {
        Record = record;
        Sharing = sharing;
        QuickImages = quickImages;
        InitializeComponent();
    }

    /// <summary>Vom Hauptfenster beim Seitenwechsel aufgerufen.</summary>
    public void SetActive(bool active)
    {
        // Firewall-Status und Adressen auffrischen, wie beim Öffnen der Recordings-Seite.
        if (active) Sharing.OnActivated();
    }

    /// <summary>x:Bind-Funktion: Regler gedimmt anzeigen, wenn der Kompressor aus ist.</summary>
    public double CompressorOpacity(bool enabled) => enabled ? 1.0 : 0.5;

    // ---------- Dateiauswahl ----------

    private async void PickLut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await FilePickers.PickFileAsync([".cube"]);
            if (file is not null)
                await Record.SetLutFileAsync(file);
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "LUT wählen"); }
    }

    private async void PickOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await FilePickers.PickFolderAsync();
            if (folder is not null) Record.SetOutputFolder(folder);
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "Aufnahmeordner wählen"); }
    }

    private async void PickRecordingsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await FilePickers.PickFolderAsync();
            if (folder is not null) Record.SetRecordingsFolder(folder);
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "Recordings-Ordner wählen"); }
    }

    private async void PickQuickImagesFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await FilePickers.PickFolderAsync(Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary);
            if (folder is not null) await QuickImages.SetFolderAsync(folder);
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "Bildordner wählen"); }
    }

    // ---------- Webserver ----------

    private void ServerUrl_Click(object sender, RoutedEventArgs e)
    {
        if (Sharing.ServerUrl is not { } url) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { ErrorReporter.Log(ex, "Übersicht im Browser öffnen"); }
    }

    private void CopyServerUrl_Click(object sender, RoutedEventArgs e)
    {
        if (Sharing.ServerUrl is not { } url) return;
        try
        {
            var package = new DataPackage();
            package.SetText(url);
            Clipboard.SetContent(package);
            Sharing.InfoMessage = "Link kopiert.";
        }
        catch (Exception ex) { ErrorReporter.Log(ex, "Link kopieren"); }
    }

    // ---------- Meldungen ----------

    private void RecordError_Closed(InfoBar sender, object args) => Record.ErrorMessage = null;
    private void SharingError_Closed(InfoBar sender, object args) => Sharing.ErrorMessage = null;
    private void SharingInfo_Closed(InfoBar sender, object args) => Sharing.InfoMessage = null;
}
