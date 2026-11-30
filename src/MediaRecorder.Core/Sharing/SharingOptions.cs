namespace MediaRecorder.Core.Sharing;

/// <summary>Einstellungen der Seite „Recordings“ und des Download-Servers. Werden als JSON gespeichert.</summary>
public sealed class SharingOptions
{
    public const int DefaultPort = 8090;

    /// <summary>Server beim nächsten Start der App wieder einschalten.</summary>
    public bool ServerEnabled { get; set; }

    public int Port { get; set; } = DefaultPort;

    /// <summary>Zuletzt gewählte Adresse für die Links. Null oder nicht mehr vorhanden = beste automatisch.</summary>
    public string? PreferredAddress { get; set; }

    public static bool IsValidPort(int port) => port is >= 1024 and <= 65535;
}
