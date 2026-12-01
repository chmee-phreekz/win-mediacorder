using System;
using System.Linq;
using MediaRecorder.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaRecorder.App;

public sealed partial class MainWindow : Window
{
    // Alle Seiten leben über die ganze Sitzung: eine laufende Aufnahme, ein Export oder der
    // Download-Server läuft weiter, wenn man die Seite wechselt.
    // RecordPage zuerst: sie meldet den Aufnahmeordner, aus dem sich der Recordings-Ordner ergibt.
    private readonly RecordPage _recordPage = new();
    private readonly EditPage _editPage = new();
    private readonly RecordingsPage _recordingsPage = new();
    // Einstellungen nutzen dieselben ViewModels wie Aufnahme-, Schnitt- und Recordings-Seite.
    private readonly SettingsPage _settingsPage;
    private bool _shutdownDone;

    public MainWindow()
    {
        _settingsPage = new SettingsPage(_recordPage.ViewModel, _recordingsPage.ViewModel, _editPage.QuickImages);
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // Versionsnummer in der Titelleiste, zentral gepflegt in Version.props.
        Title = $"Media Recorder · {Services.AppVersion.Display}";
        TitleText.Text = Title;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1600, 960));
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Closing += OnClosing;

        // Alle Seiten liegen dauerhaft im Fenster und werden nur ein- und ausgeblendet.
        // Ein MediaPlayerElement, das aus dem visuellen Baum genommen und wieder eingehängt wird
        // (Frame.Content-Wechsel), führt in WinUI 3 zu nativen Abstürzen (0xC000027B).
        // Das Grid entsteht hier im Code, damit es nicht vom generierten XAML-Code abhängt.
        _editPage.Visibility = Visibility.Collapsed;
        _recordingsPage.Visibility = Visibility.Collapsed;
        _settingsPage.Visibility = Visibility.Collapsed;
        _recordPage.OpenSettingsRequested += (_, _) => Nav.SelectedItem = SettingsItem;
        _recordingsPage.OpenSettingsRequested += (_, _) => Nav.SelectedItem = SettingsItem;
        var pageHost = new Grid();
        pageHost.Children.Add(_recordPage);
        pageHost.Children.Add(_editPage);
        pageHost.Children.Add(_recordingsPage);
        pageHost.Children.Add(_settingsPage);
        Nav.Content = pageHost;

        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First();
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        try
        {
            var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
            Services.ErrorReporter.Log(null, $"Seitenwechsel: {tag}");
            bool edit = tag == "edit";
            bool recordings = tag == "recordings";
            bool settings = tag == "settings";
            bool record = !edit && !recordings && !settings;
            // Nur Sichtbarkeit umschalten, nie aus dem Baum entfernen (siehe Konstruktor).
            _recordPage.Visibility = record ? Visibility.Visible : Visibility.Collapsed;
            _editPage.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
            _recordingsPage.Visibility = recordings ? Visibility.Visible : Visibility.Collapsed;
            _settingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
            _recordPage.SetActive(record);
            _editPage.SetActive(edit);
            _recordingsPage.SetActive(recordings);
            _settingsPage.SetActive(settings);
        }
        catch (Exception ex)
        {
            Services.ErrorReporter.Report(ex, "Seitenwechsel");
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownDone) return;
        args.Cancel = true;

        if (!await _editPage.ConfirmCloseAsync())
            return;

        try
        {
            // Laufende Aufnahme sauber finalisieren, sonst ist die MP4-Datei unbrauchbar.
            await _recordPage.ShutdownAsync();
            await _editPage.ShutdownAsync();
            await _recordingsPage.ShutdownAsync();
        }
        finally
        {
            _shutdownDone = true;
            Services.ErrorReporter.EndSession();
            Close();
        }
    }
}
