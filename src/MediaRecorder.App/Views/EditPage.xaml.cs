using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaRecorder.App.Controls;
using MediaRecorder.App.Services;
using MediaRecorder.App.Services.Editing;
using MediaRecorder.App.ViewModels;
using MediaRecorder.Core.Editing;
using MediaRecorder.Core.Video;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace MediaRecorder.App.Views;

public sealed partial class EditPage : Page
{
    public EditViewModel ViewModel { get; }

    /// <summary>Bild-Schnellzugriff; dieselbe Instanz bedient der Einstellungs-Tab (Ordner, Aktualisieren).</summary>
    public QuickImagesViewModel QuickImages { get; } = new();
    // Feste Kacheln (die Sammlung hat immer QuickImages.SlotCount Einträge).
    public QuickImageItem Slot0 => QuickImages.Slots[0];
    public QuickImageItem Slot1 => QuickImages.Slots[1];
    public QuickImageItem Slot2 => QuickImages.Slots[2];

    public EditPage()
    {
        ViewModel = new EditViewModel(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        InitializeComponent();

        Preview.SetMediaPlayer(ViewModel.Player);
        FormatBox.SelectedItem = ViewModel.Format;

        TimelineView.Timeline = ViewModel.Timeline;
        TimelineView.WaveformProvider = ViewModel.GetWaveform;
        ViewModel.WaveformsChanged += (_, _) => TimelineView.Refresh();
        TimelineView.FrameRate = ViewModel.Format.FrameRate;
        TimelineView.PlayheadScrubbed += (_, t) => ViewModel.Seek(t);
        TimelineView.SelectionChanged += (_, id) => ViewModel.SelectedClipId = id;
        TimelineView.AssetDropped += (_, e) => ViewModel.AddAsset(e.AssetId, e.Track, e.Time);
        TimelineView.EditRejected += (_, msg) => ViewModel.InfoMessage = msg;
        TimelineView.EffectDropped += async (_, e) => await ApplyEffectAsync(e);
        TimelineView.ClipMenuProvider = BuildClipMenu;
        TimelineView.Markers = ViewModel.Markers;
        TimelineView.MarkerClicked += (_, id) => ViewModel.SelectMarker(id);
        TimelineView.MarkerMenuProvider = BuildMarkerMenu;
        ApplyZoom(ZoomSlider.Value);

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        RegisterShortcuts();
    }

    // ---------- Verbindung ViewModel <-> Timeline-Control ----------

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(EditViewModel.Playhead):
                TimelineView.Playhead = ViewModel.Playhead;
                if (ViewModel.IsPlaying) TimelineView.EnsurePlayheadVisible();
                break;
            case nameof(EditViewModel.SelectedAsset):
                if (!ReferenceEquals(AssetList.SelectedItem, ViewModel.SelectedAsset)) AssetList.SelectedItem = ViewModel.SelectedAsset;
                break;
            case nameof(EditViewModel.SelectedClipId):
                TimelineView.SelectedClipId = ViewModel.SelectedClipId;
                break;
            case nameof(EditViewModel.SelectedMarkerId):
                TimelineView.SelectedMarkerId = ViewModel.SelectedMarkerId;
                break;
            case nameof(EditViewModel.InPoint):
            case nameof(EditViewModel.OutPoint):
                TimelineView.SetRange(ViewModel.InPoint, ViewModel.OutPoint);
                break;
            case nameof(EditViewModel.Format):
                if (!Equals(FormatBox.SelectedItem, ViewModel.Format)) FormatBox.SelectedItem = ViewModel.Format;
                TimelineView.FrameRate = ViewModel.Format.FrameRate;
                LayoutPreviewFrame();
                break;
        }
    }

    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatBox.SelectedItem is ProjectFormat f && f != ViewModel.Format)
            ViewModel.Format = f;
    }

    // ---------- Vorschau: Projektbild seitenrichtig und größtmöglich ----------

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutPreviewFrame();

    private void LayoutPreviewFrame()
    {
        var r = Geometry.AspectFit(ViewModel.Format.Width, ViewModel.Format.Height,
            PreviewHost.ActualWidth - 16, PreviewHost.ActualHeight - 16);
        PreviewFrame.Width = Math.Max(0, r.Width);
        PreviewFrame.Height = Math.Max(0, r.Height);
    }

    // ---------- Import ----------

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try { await PickAndImportAsync(); }
        catch (Exception ex) { ErrorReporter.Report(ex, "Medien importieren"); }
    }

    private async Task PickAndImportAsync()
    {
        var paths = await FilePickers.PickFilesAsync(MediaImportService.AllExtensions);
        if (paths.Count == 0) return;

        var files = new System.Collections.Generic.List<StorageFile>(paths.Count);
        foreach (var path in paths)
            files.Add(await StorageFile.GetFileFromPathAsync(path));
        await ViewModel.ImportFilesAsync(files);
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Importieren";
        }
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var files = items.OfType<StorageFile>().Where(f => MediaImportService.KindFromPath(f.Path) is not null).ToList();
            if (files.Count < items.Count)
                ViewModel.InfoMessage = "Einige Dateien wurden übersprungen (Ordner oder nicht unterstützter Typ).";
            await ViewModel.ImportFilesAsync(files);
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ---------- Medienpool ----------

    private void AssetList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.SelectedAsset = AssetList.SelectedItem as MediaAssetItem;

    private void AssetList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (e.Items.FirstOrDefault() is MediaAssetItem item)
        {
            e.Data.SetText(TimelineControl.DragPrefix + item.Asset.Id);
            e.Data.RequestedOperation = DataPackageOperation.Copy;
        }
    }

    private void AssetList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        ViewModel.AddToDefaultTrackCommand.Execute(null);

    private async void RemoveSelectedAsset_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedAsset is { } item) await RemoveAssetAsync(item);
    }

    private async void RemoveAsset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MediaAssetItem item) await RemoveAssetAsync(item);
    }

    private async Task RemoveAssetAsync(MediaAssetItem item)
    {
        int used = ViewModel.CountClipsUsing(item);
        if (used > 0 && !await ConfirmAsync("Medium entfernen?",
                $"„{item.Name}“ wird in {used} Clip(s) auf der Timeline verwendet. Diese Clips werden ebenfalls entfernt.",
                "Entfernen"))
            return;
        ViewModel.RemoveAssetCommand.Execute(item);
    }

    // ---------- Bild-Schnellzugriff ----------

    private QuickImageItem? SlotOf(object sender) =>
        (sender as FrameworkElement)?.Tag is string tag && int.TryParse(tag, out var i) && i >= 0 && i < QuickImages.Slots.Count
            ? QuickImages.Slots[i] : null;

    private void QuickImage_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (SlotOf(sender)?.Asset is not { } asset)
        {
            args.Cancel = true;
            return;
        }
        // Wie ein Eintrag aus dem Medienpool: die Timeline legt das Medium mit dieser Id ab.
        ViewModel.RegisterQuickImage(asset);
        args.Data.SetText(TimelineControl.DragPrefix + asset.Id);
        args.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private void QuickImage_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (SlotOf(sender)?.Asset is { } asset) ViewModel.AddQuickImage(asset);
    }

    public double TileOpacity(bool filled) => filled ? 1.0 : 0.45;

    // ---------- Effekte ----------

    private void EffectTile_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if ((sender as FrameworkElement)?.Tag is not string name || !Enum.TryParse<EffectTool>(name, out var tool)) return;
        args.Data.SetText(TimelineControl.EffectDragPrefix + name);
        args.Data.Properties[TimelineControl.EffectDragProperty] = name;
        args.Data.RequestedOperation = DataPackageOperation.Copy;
        TimelineView.PendingEffectDrag = tool;
    }

    private void EffectTile_DropCompleted(UIElement sender, DropCompletedEventArgs args) => TimelineView.PendingEffectDrag = null;

    private async Task ApplyEffectAsync(EffectDroppedEventArgs e)
    {
        try
        {
            string? lut = null;
            if (e.Tool == EffectTool.ColorLut)
            {
                // Erst prüfen, ob der Effekt hier passt, dann nach der Datei fragen.
                try { ViewModel.Timeline.ResolveTool(e.ClipId, e.Tool, e.AtHead); }
                catch (InvalidOperationException ex) { ViewModel.InfoMessage = ex.Message; return; }
                lut = await PickLutAsync();
                if (lut is null) return;
            }
            ViewModel.ApplyEffectTool(e.ClipId, e.Tool, e.AtHead, lut);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Effekt anwenden");
        }
    }

    /// <summary>Fragt nach einer .cube-Datei und prüft, ob sie lesbar ist. null = abgebrochen oder ungültig.</summary>
    private async Task<string?> PickLutAsync()
    {
        var path = await FilePickers.PickFileAsync([".cube"]);
        if (path is null) return null;
        try
        {
            CubeLut.Load(path);
            return path;
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"LUT-Datei kann nicht gelesen werden: {ex.Message}";
            return null;
        }
    }

    private static readonly double[] EffectDurations = [0.5, 1, 2, 3, 5];

    /// <summary>Rechtsklick auf einen Clip: Effekte anpassen oder entfernen.</summary>
    private MenuFlyout BuildMarkerMenu(TimelineMarker marker)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem
        {
            Text = $"Marker bei {Timecode.Format(marker.Time, ViewModel.Format.FrameRate)}",
            IsEnabled = false,
        });
        menu.Items.Add(new MenuFlyoutSeparator());

        var colors = new MenuFlyoutSubItem { Text = "Farbe", Icon = new FontIcon { Glyph = "\uE790" } };
        for (int i = 0; i < TimelineControl.MarkerColors.Length; i++)
        {
            int index = i;
            var (name, color) = TimelineControl.MarkerColors[i];
            var item = new ToggleMenuFlyoutItem
            {
                Text = name,
                IsChecked = marker.ColorIndex == index,
                Icon = new FontIcon { Glyph = "\uEA3B", Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(color) },
            };
            item.Click += (_, _) => ViewModel.SetMarkerColor(marker.Id, index);
            colors.Items.Add(item);
        }
        menu.Items.Add(colors);

        var delete = new MenuFlyoutItem
        {
            Text = "Marker löschen",
            Icon = new FontIcon { Glyph = "\uE74D" },
            KeyboardAcceleratorTextOverride = "Entf",
        };
        delete.Click += (_, _) => ViewModel.DeleteMarker(marker.Id);
        menu.Items.Add(delete);
        return menu;
    }

    private MenuFlyout BuildClipMenu(TimelineClip clip)
    {
        var menu = new MenuFlyout();
        if (clip.Effects.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "Keine Effekte. Symbole links neben der Timeline auf den Clip ziehen.", IsEnabled = false });
            return menu;
        }

        foreach (var effect in clip.Effects)
        {
            var kind = effect.Kind;
            var sub = new MenuFlyoutSubItem { Text = ClipEffects.Name(kind) };
            if (effect.HasDuration)
            {
                var current = ClipEffects.DurationOf(clip, kind);
                foreach (var seconds in EffectDurations)
                {
                    var d = TimeSpan.FromSeconds(seconds);
                    bool fits = d <= TimeSpan.FromTicks(clip.Duration.Ticks / 2);
                    var item = new RadioMenuFlyoutItem
                    {
                        Text = $"{seconds:0.#} s",
                        GroupName = "dur" + kind,
                        IsChecked = Math.Abs((current - d).TotalMilliseconds) < 1,
                        IsEnabled = fits,
                    };
                    item.Click += (_, _) => ViewModel.SetEffectDuration(clip.Id, kind, d);
                    sub.Items.Add(item);
                }
                sub.Items.Add(new MenuFlyoutSeparator());
            }
            else if (kind == ClipEffectKind.ColorLut)
            {
                var other = new MenuFlyoutItem { Text = "Andere LUT-Datei…" };
                other.Click += async (_, _) =>
                {
                    if (await PickLutAsync() is { } path && ViewModel.Timeline.Find(clip.Id) is not null)
                        ViewModel.Timeline.SetEffect(clip.Id, effect with { LutPath = path });
                };
                sub.Items.Add(other);
                if (!string.IsNullOrEmpty(effect.LutPath))
                    sub.Items.Add(new MenuFlyoutItem { Text = Path.GetFileName(effect.LutPath), IsEnabled = false });
                sub.Items.Add(new MenuFlyoutSeparator());
            }
            var remove = new MenuFlyoutItem { Text = "Entfernen", Icon = new FontIcon { Glyph = "\uE74D" } };
            remove.Click += (_, _) => ViewModel.RemoveEffect(clip.Id, kind);
            sub.Items.Add(remove);
            menu.Items.Add(sub);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "Alle Effekte entfernen", Icon = new FontIcon { Glyph = "\uE74D" } };
        clear.Click += (_, _) => ViewModel.ClearEffects(clip.Id);
        menu.Items.Add(clear);
        return menu;
    }

    public Visibility IsEmpty(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---------- Zoom ----------

    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (TimelineView is not null) ApplyZoom(e.NewValue);
    }

    /// <summary>Logarithmischer Zoom: 0 → 2 px/s, 100 → 800 px/s.</summary>
    private void ApplyZoom(double slider) => TimelineView.PixelsPerSecond = 2 * Math.Pow(400, slider / 100);

    private void ZoomFit_Click(object sender, RoutedEventArgs e)
    {
        TimelineView.ZoomToFit();
        ZoomSlider.ValueChanged -= ZoomSlider_ValueChanged;
        ZoomSlider.Value = Math.Log(TimelineView.PixelsPerSecond / 2) / Math.Log(400) * 100;
        ZoomSlider.ValueChanged += ZoomSlider_ValueChanged;
    }

    // ---------- Export ----------

    private async void Export_Click(object sender, RoutedEventArgs e) => await ShowExportAsync();

    private async Task ShowExportAsync()
    {
        if (!ViewModel.CanExport) return;
        var settings = ViewModel.DefaultExportSettings();
        // Fertige Schnitte gehören in den Ordner „Recordings“ im Aufnahmeordner: dort listet sie die
        // Recordings-Seite und bietet sie zum Download an. Ein anderes Ziel bleibt im Dialog wählbar.
        string folder;
        try { folder = Services.Sharing.RecordingsLocation.EnsureFolder(); }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Recordings-Ordner anlegen");
            folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        }
        // Projektname von der Aufnahmeseite: „Projektname_rdy_Datum_Uhrzeit“ (fertig geschnittene Version).
        string baseName;
        try { baseName = Services.Recording.RecordingSettingsStore.Load().BuildExportFileName(); }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Projektname für Export lesen");
            baseName = new global::MediaRecorder.Core.Recording.RecordingOptions().BuildExportFileName();
        }
        var suggested = global::MediaRecorder.Core.Recording.RecordingOptions.UniquePath(folder, baseName, settings.FileExtension);

        var dialog = new ExportDialog(settings, ViewModel.Format.AspectRatio, ViewModel.Timeline.Duration, suggested)
        {
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var target = dialog.TargetPath;
        if (File.Exists(target) && !await ConfirmAsync("Datei überschreiben?", $"„{Path.GetFileName(target)}“ existiert bereits.", "Überschreiben"))
            return;

        await ViewModel.ExportAsync(dialog.Settings, target);
    }

    // ---------- Tastenkürzel ----------

    private void RegisterShortcuts()
    {
        // Leertaste: ausschließlich Wiedergabe/Pause. Der Hauptweg ist PreviewKeyDown (siehe unten), damit ein
        // fokussierter Knopf, eine Liste oder ein Auswahlfeld die Taste nicht für sich nimmt. Der Beschleuniger
        // greift, wenn der Fokus gerade außerhalb der Seite liegt (z. B. auf dem Navigationsmenü).
        Add(VirtualKey.Space, VirtualKeyModifiers.None, TogglePlayFromSpace);
        Add(VirtualKey.C, VirtualKeyModifiers.None, () => ViewModel.SplitCommand.Execute(null));
        Add(VirtualKey.Delete, VirtualKeyModifiers.None, () => ViewModel.DeleteSelectionCommand.Execute(null));
        Add(VirtualKey.Delete, VirtualKeyModifiers.Shift, () => ViewModel.RippleDeleteClipCommand.Execute(null));
        Add(VirtualKey.I, VirtualKeyModifiers.None, () => ViewModel.SetInPointCommand.Execute(null));
        Add(VirtualKey.O, VirtualKeyModifiers.None, () => ViewModel.SetOutPointCommand.Execute(null));
        Add(VirtualKey.X, VirtualKeyModifiers.None, () => ViewModel.CutRangeCommand.Execute(null));
        Add(VirtualKey.M, VirtualKeyModifiers.None, () => ViewModel.AddMarkerCommand.Execute(null));
        Add(VirtualKey.M, VirtualKeyModifiers.Shift, () => ViewModel.ToggleMuteCommand.Execute(null));
        Add(VirtualKey.Left, VirtualKeyModifiers.Shift, () => ViewModel.GoToPreviousMarkerCommand.Execute(null));
        Add(VirtualKey.Right, VirtualKeyModifiers.Shift, () => ViewModel.GoToNextMarkerCommand.Execute(null));
        Add(VirtualKey.Left, VirtualKeyModifiers.None, () => ViewModel.StepBackCommand.Execute(null));
        Add(VirtualKey.Right, VirtualKeyModifiers.None, () => ViewModel.StepForwardCommand.Execute(null));
        Add(VirtualKey.Home, VirtualKeyModifiers.None, () => ViewModel.GoToStartCommand.Execute(null));
        Add(VirtualKey.End, VirtualKeyModifiers.None, () => ViewModel.GoToEndCommand.Execute(null));
        Add(VirtualKey.Z, VirtualKeyModifiers.Control, () => { if (ViewModel.CanUndo) ViewModel.UndoCommand.Execute(null); });
        Add(VirtualKey.Y, VirtualKeyModifiers.Control, () => { if (ViewModel.CanRedo) ViewModel.RedoCommand.Execute(null); });
        Add(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => { if (ViewModel.CanRedo) ViewModel.RedoCommand.Execute(null); });
        Add(VirtualKey.I, VirtualKeyModifiers.Control, () => _ = PickAndImportAsync());
        Add(VirtualKey.E, VirtualKeyModifiers.Control, () => _ = ShowExportAsync());
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
    }

    private long _lastSpaceToggle;

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Space || ShortcutsBlocked()) return;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            return;
        e.Handled = true; // kein Klick auf den fokussierten Knopf, keine Listenauswahl
        if (e.KeyStatus.WasKeyDown) return; // gehaltene Taste nicht wiederholt umschalten
        TogglePlayFromSpace();
    }

    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        // Knöpfe lösen bei Leertaste erst beim Loslassen aus: auch das abfangen.
        if (e.Key == VirtualKey.Space && !ShortcutsBlocked()) e.Handled = true;
    }

    private void TogglePlayFromSpace()
    {
        // Doppelte Auslösung (PreviewKeyDown und Beschleuniger für denselben Tastendruck) vermeiden.
        long now = Environment.TickCount64;
        if (now - _lastSpaceToggle < 150) return;
        _lastSpaceToggle = now;
        ViewModel.PlayPauseCommand.Execute(null);
    }

    /// <summary>
    /// Tastenkürzel ruhen, solange in ein Textfeld getippt wird oder ein Dialog (z. B. Export) offen ist.
    /// </summary>
    private bool ShortcutsBlocked()
    {
        if (XamlRoot is null) return true;
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox or AutoSuggestBox or PasswordBox or RichEditBox)
            return true;
        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            if (popup.Child is ContentDialog) return true;
        return false;
    }

    private void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var acc = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        acc.Invoked += (_, args) =>
        {
            // Tastenkürzel nicht auslösen, während in ein Textfeld getippt wird oder ein Dialog offen ist.
            if (ShortcutsBlocked()) return;
            args.Handled = true;
            action();
        };
        KeyboardAccelerators.Add(acc);
    }

    // ---------- Lebenszyklus ----------

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) => ViewModel.ErrorMessage = null;
    private void InfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) => ViewModel.InfoMessage = null;

    /// <summary>Fragt nach, wenn beim Schließen noch ein Export läuft. true = Schließen erlaubt.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!ViewModel.IsExporting) return true;
        return await ConfirmAsync("Export läuft", "Beim Beenden wird der laufende Export abgebrochen.", "Abbrechen und beenden");
    }

    /// <summary>Vom MainWindow beim Seitenwechsel aufgerufen; beim Verlassen wird die Wiedergabe angehalten.</summary>
    public void SetActive(bool active)
    {
        if (!active) ViewModel.PausePlayback();
    }

    public ValueTask ShutdownAsync() => ViewModel.DisposeAsync();

    private async Task<bool> ConfirmAsync(string title, string message, string primary)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primary,
            CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Close,
            // Beim Schließen kann die Schnittseite gerade nicht sichtbar sein -> XamlRoot des Fensters nehmen.
            XamlRoot = XamlRoot ?? App.MainWindow.Content.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
