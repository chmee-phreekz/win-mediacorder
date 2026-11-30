using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaRecorder.App.Services;
using MediaRecorder.App.Services.Sharing;
using MediaRecorder.Core.Sharing;
using Microsoft.UI.Dispatching;

namespace MediaRecorder.App.ViewModels;

/// <summary>
/// Seite „Recordings“: Liste der fertigen Schnitte im Recordings-Ordner und der Download-Server fürs Intranet.
/// Der Server läuft unabhängig von der sichtbaren Seite weiter, solange er eingeschaltet ist.
/// </summary>
public sealed partial class RecordingsViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _ui;
    private readonly DownloadServer _server;
    private readonly SharingOptions _options;
    private readonly DispatcherQueueTimer _rescanTimer;
    private readonly ConcurrentDictionary<string, TimeSpan> _durations = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _loading;
    private bool _refreshingAddresses;
    private int _scanVersion;
    private bool _disposed;

    public RecordingsViewModel(DispatcherQueue ui)
    {
        _ui = ui;
        _options = SharingSettingsStore.Load();
        _loading = true;
        try { Port = _options.Port; }
        finally { _loading = false; }

        _server = new DownloadServer(() => RecordingsLocation.Folder)
        {
            Title = "Media Recorder",
            DurationLookup = path => _durations.TryGetValue(path, out var d) ? d : null,
        };
        _server.Message += (_, m) => ErrorReporter.Log(null, "Download-Server: " + m);

        _rescanTimer = ui.CreateTimer();
        _rescanTimer.Interval = TimeSpan.FromMilliseconds(700);
        _rescanTimer.IsRepeating = false;
        _rescanTimer.Tick += (_, _) => _ = RefreshAsync();

        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CountText));
        };
        RecordingsLocation.Changed += (_, _) => OnFolderChanged();
        RecordingsLocation.FileAdded += (_, _) => ScheduleRescan();
        // Kommt aus einem Hintergrund-Thread (WLAN gewechselt, Kabel gesteckt ...).
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public ObservableCollection<RecordingItem> Items { get; } = new();
    public ObservableCollection<LanAddress> Addresses { get; } = new();

    [ObservableProperty] public partial LanAddress? SelectedAddress { get; set; }
    [ObservableProperty] public partial bool ServerEnabled { get; set; }
    [ObservableProperty] public partial double Port { get; set; }
    [ObservableProperty] public partial string? ServerUrl { get; set; }
    [ObservableProperty] public partial string ServerStatusText { get; set; } = "Aus. Einschalten, um die Dateien im lokalen Netz (WLAN) anzubieten.";
    [ObservableProperty] public partial FirewallState Firewall { get; set; }
    [ObservableProperty] public partial bool IsFirewallBusy { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial string? InfoMessage { get; set; }
    [ObservableProperty] public partial string FolderPath { get; set; } = "";

    public bool IsEmpty => Items.Count == 0;
    public string CountText => Items.Count == 1 ? "1 Datei" : $"{Items.Count} Dateien";
    public bool HasServerUrl => ServerUrl is not null;
    public bool FirewallMissing => Firewall == FirewallState.Missing;

    public string FirewallText => Firewall switch
    {
        FirewallState.Open => $"Firewall: Port {CurrentPort} ist fürs lokale Netz freigegeben.",
        FirewallState.Missing => $"Firewall: Port {CurrentPort} ist nicht freigegeben. Smartphones erreichen den Server dann meist nicht.",
        _ => "Firewall: Status unbekannt.",
    };

    private int CurrentPort => _options.Port;

    partial void OnServerUrlChanged(string? value) => OnPropertyChanged(nameof(HasServerUrl));
    partial void OnFirewallChanged(FirewallState value)
    {
        OnPropertyChanged(nameof(FirewallText));
        OnPropertyChanged(nameof(FirewallMissing));
    }

    /// <summary>Einmal nach dem Laden der Seite: Ordner überwachen, Liste lesen, Server wie zuletzt starten.</summary>
    public async Task InitializeAsync()
    {
        RefreshAddresses();
        SetupWatcher();
        if (_options.ServerEnabled) ServerEnabled = true;
        await RefreshAsync();
        await UpdateFirewallAsync();
    }

    // ------------------------------------------------------------ Server

    partial void OnServerEnabledChanged(bool value)
    {
        if (_loading) return;
        if (value) StartServer(userAction: true);
        else _ = StopServerAsync();
    }

    private void StartServer(bool userAction)
    {
        int port = _options.Port;
        try
        {
            RecordingsLocation.EnsureFolder();
            if (!_server.IsRunning) _server.Start(port);
            ErrorReporter.Log(null, $"Download-Server gestartet auf Port {port}, Ordner {RecordingsLocation.Folder}");
            if (userAction && !_options.ServerEnabled)
            {
                _options.ServerEnabled = true;
                SharingSettingsStore.Save(_options);
            }
            ErrorMessage = null;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            ErrorMessage = $"Port {port} ist schon belegt (anderes Programm oder zweite Instanz). Bitte einen anderen Port wählen.";
            SetServerEnabledSilently(false);
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Download-Server starten");
            ErrorMessage = $"Der Download-Server ließ sich nicht starten: {ex.Message}";
            SetServerEnabledSilently(false);
        }
        UpdateLinks();
    }

    private async Task StopServerAsync()
    {
        try
        {
            await _server.StopAsync();
            ErrorReporter.Log(null, "Download-Server gestoppt");
        }
        catch (Exception ex) { ErrorReporter.Log(ex, "Download-Server stoppen"); }
        if (_options.ServerEnabled && !_disposed)
        {
            _options.ServerEnabled = false;
            SharingSettingsStore.Save(_options);
        }
        UpdateLinks();
    }

    private void SetServerEnabledSilently(bool value)
    {
        _loading = true;
        try { ServerEnabled = value; }
        finally { _loading = false; }
    }

    partial void OnPortChanged(double value)
    {
        if (_loading) return;
        int port = double.IsNaN(value) ? 0 : (int)Math.Round(value);
        if (!SharingOptions.IsValidPort(port))
        {
            ErrorMessage = "Bitte einen Port zwischen 1024 und 65535 wählen.";
            _ui.TryEnqueue(() =>
            {
                _loading = true;
                try { Port = _options.Port; }
                finally { _loading = false; }
            });
            return;
        }
        if (port == _options.Port) return;
        _options.Port = port;
        SharingSettingsStore.Save(_options);
        OnPropertyChanged(nameof(FirewallText));
        _ = RestartAfterPortChangeAsync();
    }

    private async Task RestartAfterPortChangeAsync()
    {
        if (_server.IsRunning)
        {
            await _server.StopAsync();
            StartServer(userAction: false);
        }
        else
        {
            UpdateLinks();
        }
        await UpdateFirewallAsync();
    }

    partial void OnSelectedAddressChanged(LanAddress? value)
    {
        if (_refreshingAddresses) return;
        if (value is not null && _options.PreferredAddress != value.Text)
        {
            _options.PreferredAddress = value.Text;
            SharingSettingsStore.Save(_options);
        }
        UpdateLinks();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _ui.TryEnqueue(() =>
    {
        try { RefreshAddresses(); }
        catch (Exception ex) { ErrorReporter.Log(ex, "Netzwerkadressen aktualisieren"); }
    });

    private void RefreshAddresses()
    {
        var found = NetworkAddresses.Discover();
        var wanted = SelectedAddress?.Text ?? _options.PreferredAddress;
        _refreshingAddresses = true;
        try
        {
            Addresses.Clear();
            foreach (var a in found) Addresses.Add(a);
            // Die gespeicherte Wahl bleibt erhalten, auch wenn die Adresse gerade fehlt (WLAN kurz weg).
            SelectedAddress = found.FirstOrDefault(a => a.Text == _options.PreferredAddress)
                              ?? found.FirstOrDefault(a => a.Text == wanted)
                              ?? found.FirstOrDefault();
        }
        finally { _refreshingAddresses = false; }
        UpdateLinks();
    }

    /// <summary>Links aller Zeilen und die Statuszeile an Server, Adresse und Port anpassen.</summary>
    private void UpdateLinks()
    {
        var host = SelectedAddress?.Text;
        bool running = _server.IsRunning;
        int port = running ? _server.Port : _options.Port;
        foreach (var item in Items)
            item.DownloadUrl = running && host is not null ? RecordingLibrary.DownloadUrl(host, port, item.Name) : null;

        ServerUrl = running && host is not null ? RecordingLibrary.BaseUrl(host, port) : null;
        ServerStatusText = !running
            ? "Aus. Einschalten, um die Dateien im lokalen Netz (WLAN) anzubieten."
            : host is null
                ? "Läuft, aber es wurde kein Netzwerk gefunden. Ist der PC mit dem LAN/WLAN verbunden?"
                : "Läuft. Smartphones im selben Netz laden über den QR-Code einer Zeile oder über die Übersicht:";
    }

    // ------------------------------------------------------------ Firewall

    private async Task UpdateFirewallAsync()
    {
        Firewall = await FirewallService.GetStateAsync(_options.Port);
    }

    [RelayCommand]
    private async Task ConfigureFirewallAsync()
    {
        if (IsFirewallBusy) return;
        IsFirewallBusy = true;
        try
        {
            bool ok = await FirewallService.ConfigureAsync(_options.Port);
            await UpdateFirewallAsync();
            if (ok)
                InfoMessage = $"Firewall-Freigabe für Port {_options.Port} eingerichtet (nur lokales Subnetz).";
            else
                ErrorMessage = "Die Firewall-Freigabe wurde nicht eingerichtet (Adminbestätigung abgelehnt oder fehlgeschlagen).";
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Firewall-Freigabe");
            ErrorMessage = $"Firewall-Freigabe fehlgeschlagen: {ex.Message}";
        }
        finally { IsFirewallBusy = false; }
    }

    // ------------------------------------------------------------ Liste

    private void OnFolderChanged()
    {
        SetupWatcher();
        _ = RefreshAsync();
    }

    private void SetupWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        FolderPath = RecordingsLocation.Folder;
        try
        {
            var folder = RecordingsLocation.EnsureFolder();
            var w = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            FileSystemEventHandler changed = (_, e) => { if (RecordingLibrary.IsMediaFile(e.Name ?? "")) _ui.TryEnqueue(ScheduleRescan); };
            w.Created += changed;
            w.Deleted += changed;
            w.Changed += changed;
            // Umbenennen: auch das Fertigstellen eines Exports (*.exporting.mp4 -> *.mp4).
            w.Renamed += (_, _) => _ui.TryEnqueue(ScheduleRescan);
            w.Error += (_, _) => _ui.TryEnqueue(ScheduleRescan);
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Recordings-Ordner überwachen");
            ErrorMessage = $"Der Ordner „{RecordingsLocation.Folder}“ ist nicht verfügbar: {ex.Message}";
        }
    }

    private void ScheduleRescan()
    {
        if (_disposed) return;
        _rescanTimer.Stop();
        _rescanTimer.Start();
    }

    /// <summary>Ordner neu einlesen. Unveränderte Dateien behalten ihre Zeile (und die gelesenen Metadaten).</summary>
    public async Task RefreshAsync()
    {
        int version = ++_scanVersion;
        var folder = RecordingsLocation.Folder;
        FolderPath = folder;
        var files = await Task.Run(() => RecordingLibrary.List(folder));
        if (version != _scanVersion || _disposed) return;

        var next = files.Select(f => Items.FirstOrDefault(i => i.Matches(f)) ?? new RecordingItem(f)).ToList();
        for (int i = 0; i < next.Count; i++)
        {
            int idx = Items.IndexOf(next[i]);
            if (idx < 0) Items.Insert(i, next[i]);
            else if (idx != i) Items.Move(idx, i);
        }
        while (Items.Count > next.Count) Items.RemoveAt(Items.Count - 1);
        UpdateLinks();

        foreach (var item in next.Where(i => i.Duration is null).ToList())
        {
            var info = await RecordingInfoReader.ReadAsync(item.FullPath, item.SizeBytes);
            if (version != _scanVersion || _disposed) return;
            item.Duration = info.Duration;
            item.BitrateBps = info.BitrateBps;
            if (info.Duration > TimeSpan.Zero) _durations[item.FullPath] = info.Duration;
        }
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        RefreshAddresses();
        await RefreshAsync();
        await UpdateFirewallAsync();
    }

    /// <summary>Beim Wechsel auf die Seite: Adressen, Liste und Firewall-Status auffrischen.</summary>
    public void OnActivated() => _ = RefreshAllAsync();

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            var folder = RecordingsLocation.EnsureFolder();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
    }

    public void OpenFile(RecordingItem item)
    {
        try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { ErrorMessage = $"Datei lässt sich nicht öffnen: {ex.Message}"; }
    }

    public void ShowInFolder(RecordingItem item)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ErrorMessage = ex.Message; }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _rescanTimer.Stop();
        _watcher?.Dispose();
        _watcher = null;
        await _server.DisposeAsync();
    }
}
