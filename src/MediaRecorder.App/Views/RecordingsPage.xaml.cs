using System;
using System.Threading.Tasks;
using MediaRecorder.App.Services;
using MediaRecorder.App.Services.Sharing;
using MediaRecorder.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace MediaRecorder.App.Views;

/// <summary>Seite „Recordings“: fertige Schnitte, Download-Server und QR-Codes für Smartphones.</summary>
public sealed partial class RecordingsPage : Page
{
    public RecordingsViewModel ViewModel { get; }
    private bool _initialized;

    public RecordingsPage()
    {
        ViewModel = new RecordingsViewModel(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        InitializeComponent();
        // Nicht auf Loaded warten: die Seite startet ausgeblendet, der Server soll trotzdem gleich wie zuletzt laufen.
        DispatcherQueue.TryEnqueue(InitializeOnce);
    }

    private async void InitializeOnce()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Recordings-Seite initialisieren");
        }
    }

    /// <summary>Vom Hauptfenster beim Seitenwechsel aufgerufen.</summary>
    public void SetActive(bool active)
    {
        if (!active) return;
        if (_initialized) ViewModel.OnActivated();
        else InitializeOnce();
    }

    public ValueTask ShutdownAsync() => ViewModel.DisposeAsync();

    // ---------- Zeilen-Aktionen ----------

    private async void Qr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RecordingItem item } target && item.DownloadUrl is { } url)
        {
            RecordingList.SelectedItem = item;
            await ShowQrAsync(target, item.Name, url);
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RecordingItem item }) ViewModel.OpenFile(item);
    }

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RecordingItem item }) ViewModel.ShowInFolder(item);
    }

    private void RecordingList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (RecordingList.SelectedItem is RecordingItem item) ViewModel.OpenFile(item);
    }

    // ---------- Server-Link ----------

    /// <summary>„Server-Einstellungen“: zum Einstellungs-Tab wechseln (das Hauptfenster schaltet um).</summary>
    public event EventHandler? OpenSettingsRequested;

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    private async void OverviewQr_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ServerUrl is { } url)
            await ShowQrAsync(OverviewQrButton, "Übersicht aller Dateien", url);
    }

    private void ServerUrl_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ServerUrl is not { } url) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { ErrorReporter.Log(ex, "Übersicht im Browser öffnen"); }
    }

    private void CopyServerUrl_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ServerUrl is { } url) CopyToClipboard(url);
    }

    // ---------- QR-Code ----------

    private async Task ShowQrAsync(FrameworkElement target, string title, string url)
    {
        try
        {
            var image = new Image
            {
                Width = 280,
                Height = 280,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                Source = await QrImageFactory.CreateAsync(url),
            };
            AutomationPropertiesHelper(image, $"QR-Code für {title}");

            var copy = new Button { Content = "Link kopieren" };
            copy.Click += (_, _) => CopyToClipboard(url);

            var panel = new StackPanel { Spacing = 10, MaxWidth = 300 };
            panel.Children.Add(new TextBlock
            {
                Text = title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            });
            // Weißer Rahmen um den Code (Ruhezone ist im Bild), damit Kameras ihn auch auf dunklem Grund sicher lesen.
            panel.Children.Add(new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = image,
            });
            panel.Children.Add(new TextBlock
            {
                Text = url,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            });
            panel.Children.Add(copy);
            panel.Children.Add(new TextBlock
            {
                Text = "Mit der Smartphone-Kamera scannen. Smartphone und PC müssen im selben Netz (WLAN) sein.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            });

            var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.LeftEdgeAlignedTop };
            flyout.ShowAt(target);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "QR-Code anzeigen");
        }
    }

    private static void AutomationPropertiesHelper(UIElement element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    private void CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ViewModel.InfoMessage = "Link kopiert.";
        }
        catch (Exception ex) { ErrorReporter.Log(ex, "Link kopieren"); }
    }

    // ---------- Meldungen ----------

    private void ErrorBar_Closed(InfoBar sender, object args) => ViewModel.ErrorMessage = null;
    private void InfoBar_Closed(InfoBar sender, object args) => ViewModel.InfoMessage = null;
}
