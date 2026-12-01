using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaRecorder.App.Services;
using MediaRecorder.App.Services.Editing;
using MediaRecorder.Core.Editing;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;

namespace MediaRecorder.App.ViewModels;

/// <summary>Eine Kachel im Bild-Schnellzugriff. Leer, solange der Ordner weniger Bilder hat als Kacheln.</summary>
public sealed partial class QuickImageItem : ObservableObject
{
    [ObservableProperty] public partial string? Path { get; set; }
    /// <summary>Eingelesenes Bild; null = leer oder nicht lesbar (dann nicht ziehbar).</summary>
    [ObservableProperty] public partial MediaAsset? Asset { get; set; }
    [ObservableProperty] public partial BitmapImage? Thumbnail { get; set; }
    [ObservableProperty] public partial string ToolTip { get; set; } = "";

    public bool IsFilled => Asset is not null;
    partial void OnAssetChanged(MediaAsset? value) => OnPropertyChanged(nameof(IsFilled));
}

/// <summary>
/// Bild-Schnellzugriff im Schnitt: die ersten drei Bilder (natürlich sortiert) eines in den Einstellungen gewählten
/// Ordners, als ziehbare Kacheln über dem Medienpool. Gelesen wird beim Start, beim Ordnerwechsel und per
/// „Aktualisieren“ in den Einstellungen. Eine Instanz, gemeinsam für Schnittseite und Einstellungs-Tab.
/// </summary>
public sealed partial class QuickImagesViewModel : ObservableObject
{
    private readonly MediaImportService _import = new();
    private readonly EditSettings _settings;
    private int _generation;

    public QuickImagesViewModel()
    {
        for (int i = 0; i < QuickImages.SlotCount; i++) Slots.Add(new QuickImageItem());
        _settings = EditSettingsStore.Load();
        Folder = _settings.QuickImagesFolder;
        _ = RefreshAsync();
    }

    /// <summary>Feste Anzahl Kacheln (<see cref="QuickImages.SlotCount"/>), werden beim Neueinlesen in place gefüllt.</summary>
    public ObservableCollection<QuickImageItem> Slots { get; } = new();

    [ObservableProperty] public partial string? Folder { get; private set; }
    /// <summary>Mindestens ein Bild gefunden: nur dann zeigt die Schnittseite den Bereich.</summary>
    [ObservableProperty] public partial bool HasImages { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    public bool HasFolder => !string.IsNullOrEmpty(Folder);
    partial void OnFolderChanged(string? value) => OnPropertyChanged(nameof(HasFolder));

    /// <summary>Nach jedem Neueinlesen (UI-Thread).</summary>
    public event EventHandler? Refreshed;

    public async Task SetFolderAsync(string? folder)
    {
        Folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
        _settings.QuickImagesFolder = Folder;
        EditSettingsStore.Save(_settings);
        await RefreshAsync();
    }

    [RelayCommand]
    private Task ClearFolder() => SetFolderAsync(null);

    [RelayCommand]
    private void OpenFolder()
    {
        if (Folder is null || !Directory.Exists(Folder)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Folder}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ErrorReporter.Log(ex, "Bildordner öffnen"); }
    }

    /// <summary>Liest den Ordner neu ein (Knopf „Aktualisieren“). Geänderte Dateien bekommen neue Vorschaubilder.</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        int gen = ++_generation;
        IsBusy = true;
        try
        {
            var folder = Folder;
            var paths = await Task.Run(() => QuickImages.FromFolder(folder, MediaImportService.ImageExtensions));
            if (gen != _generation) return;

            int ok = 0;
            for (int i = 0; i < Slots.Count; i++)
            {
                var slot = Slots[i];
                var path = i < paths.Count ? paths[i] : null;
                var (asset, thumb, error) = path is null ? (null, null, null) : await LoadAsync(path);
                if (gen != _generation) return;
                slot.Path = path;
                slot.Asset = asset;
                slot.Thumbnail = thumb;
                slot.ToolTip = path is null ? "Leer" : error is null
                    ? $"{Path.GetFileName(path)} · {asset!.Width}×{asset.Height}\nIn die Timeline ziehen (Doppelklick: ans Ende von V1)"
                    : $"{Path.GetFileName(path)}: {error}";
                if (asset is not null) ok++;
            }

            HasImages = ok > 0;
            StatusText = folder is null ? "Kein Ordner gewählt. Der Bereich auf der Schnittseite ist ausgeblendet."
                : !Directory.Exists(folder) ? "Ordner nicht gefunden."
                : paths.Count == 0 ? "Im Ordner liegen keine Bilder (PNG, JPG, BMP, GIF, TIFF)."
                : $"{ok} von {QuickImages.SlotCount} Plätzen belegt: " + string.Join(", ", paths.Select(p => Path.GetFileName(p)))
                  + $" · aktualisiert {DateTime.Now:HH:mm:ss}";
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Bild-Schnellzugriff einlesen");
            StatusText = $"Ordner konnte nicht gelesen werden: {ex.Message}";
        }
        finally
        {
            if (gen == _generation) IsBusy = false;
        }
    }

    private async Task<(MediaAsset? Asset, BitmapImage? Thumb, string? Error)> LoadAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var asset = await _import.ImportAsync(file);
            BitmapImage? thumb = null;
            try
            {
                // Direkt aus der Datei (nicht aus dem Windows-Thumbnail-Cache), damit „Aktualisieren“ Änderungen zeigt.
                using var stream = await file.OpenReadAsync();
                thumb = new BitmapImage { DecodePixelHeight = 64, DecodePixelType = DecodePixelType.Logical };
                await thumb.SetSourceAsync(stream);
            }
            catch (Exception ex)
            {
                ErrorReporter.Log(ex, $"Vorschaubild {Path.GetFileName(path)}");
            }
            return (asset, thumb, null);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, $"Schnellzugriff-Bild {Path.GetFileName(path)}");
            return (null, null, ex is MediaImportException ? ex.Message : "nicht lesbar");
        }
    }
}
