using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace MediaRecorder.App.Services;

/// <summary>
/// Datei- und Ordnerauswahl über die Picker des Windows App SDK (Microsoft.Windows.Storage.Pickers).
/// <para>
/// Die alten UWP-Picker (Windows.Storage.Pickers + InitializeWithWindow) brechen mit
/// COMException 0x80004005 (E_FAIL) ab, sobald die App erhöht läuft – etwa wenn Visual Studio
/// als Administrator gestartet wurde und das MSIX-Paket per F5 startet. Die SDK-Picker
/// arbeiten mit der WindowId des Hauptfensters und funktionieren auch erhöht, gepackt wie ungepackt.
/// </para>
/// Alle Methoden liefern Dateipfade; <c>null</c> bzw. eine leere Liste bedeutet „abgebrochen“.
/// </summary>
public static class FilePickers
{
    private static WindowId OwnerWindow => App.MainWindow.AppWindow.Id;

    public static async Task<IReadOnlyList<string>> PickFilesAsync(IEnumerable<string> extensions, PickerLocationId start = PickerLocationId.VideosLibrary)
    {
        var picker = new FileOpenPicker(OwnerWindow)
        {
            SuggestedStartLocation = start,
            ViewMode = PickerViewMode.Thumbnail,
        };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);

        var results = await picker.PickMultipleFilesAsync();
        return results is null
            ? Array.Empty<string>()
            : results.Where(r => r is not null && !string.IsNullOrEmpty(r.Path)).Select(r => r.Path).ToList();
    }

    public static async Task<string?> PickFileAsync(IEnumerable<string> extensions, PickerLocationId start = PickerLocationId.DocumentsLibrary)
    {
        var picker = new FileOpenPicker(OwnerWindow) { SuggestedStartLocation = start };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);

        var result = await picker.PickSingleFileAsync();
        return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
    }

    public static async Task<string?> PickFolderAsync(PickerLocationId start = PickerLocationId.VideosLibrary)
    {
        var picker = new FolderPicker(OwnerWindow) { SuggestedStartLocation = start };
        var result = await picker.PickSingleFolderAsync();
        return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
    }

    public static async Task<string?> PickSaveFileAsync(string suggestedName, string typeName, string extension, PickerLocationId start = PickerLocationId.VideosLibrary)
    {
        var picker = new FileSavePicker(OwnerWindow)
        {
            SuggestedStartLocation = start,
            SuggestedFileName = suggestedName,
            DefaultFileExtension = extension,
        };
        picker.FileTypeChoices.Add(typeName, new List<string> { extension });

        var result = await picker.PickSaveFileAsync();
        return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
    }
}
