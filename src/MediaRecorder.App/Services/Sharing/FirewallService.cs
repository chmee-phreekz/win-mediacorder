using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace MediaRecorder.App.Services.Sharing;

public enum FirewallState { Unknown, Open, Missing }

/// <summary>
/// Windows-Firewall für den Download-Server.
///
/// Die App läuft als MSIX mit runFullTrust: für solche Apps gilt die Firewall wie für normale Desktop-Programme,
/// die Paket-Capability privateNetworkClientServer allein öffnet keinen eingehenden Port. Ohne Regel erscheint
/// beim ersten Start des Servers die Windows-Sicherheitsabfrage; wer dort abbricht, erzeugt eine Sperrregel für die App.
///
/// Deshalb legt <see cref="ConfigureAsync"/> (einmal Adminbestätigung) zwei Regeln an, beide nur für das lokale Subnetz:
/// eine für den Port (übersteht App-Updates, bei denen sich der Paketpfad ändert) und eine für die App selbst.
/// Alte Regeln der App und von der Abfrage erzeugte Sperrregeln für diese App werden dabei entfernt.
/// Install-MediaRecorder.ps1 legt dieselben Regeln für den Standardport an.
/// </summary>
public static class FirewallService
{
    public const string RuleGroup = "Media Recorder";

    public static string PortRuleName(int port) => $"Media Recorder Download-Server (TCP {port})";

    /// <summary>Prüft ohne Adminrechte, ob die Port-Regel existiert.</summary>
    public static async Task<FirewallState> GetStateAsync(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", $"advfirewall firewall show rule name=\"{PortRuleName(port)}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return FirewallState.Unknown;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            var exited = p.WaitForExitAsync();
            if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(10))) != exited)
            {
                try { p.Kill(); } catch { }
                return FirewallState.Unknown;
            }
            // netsh: 0 = Regel gefunden, 1 = „Keine Regeln entsprechen den angegebenen Kriterien.“
            return p.ExitCode == 0 ? FirewallState.Open : FirewallState.Missing;
        }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Firewall-Regel prüfen");
            return FirewallState.Unknown;
        }
    }

    /// <summary>
    /// Legt die Regeln mit Adminrechten an (UAC-Abfrage). Gibt false zurück, wenn die Abfrage abgelehnt wurde
    /// oder das Skript fehlschlug.
    /// </summary>
    public static async Task<bool> ConfigureAsync(int port)
    {
        var exe = Environment.ProcessPath ?? "";
        var script = BuildScript(port, exe);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            await p.WaitForExitAsync();
            ErrorReporter.Log(null, $"Firewall-Freigabe für Port {port}: Exitcode {p.ExitCode}");
            return p.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Benutzer hat die UAC-Abfrage abgelehnt.
            return false;
        }
    }

    internal static string BuildScript(int port, string exePath)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("try {");
        sb.AppendLine($"  $group = {Q(RuleGroup)}");
        sb.AppendLine($"  $exe = {Q(exePath)}");
        sb.AppendLine("  Get-NetFirewallRule -Group $group -ErrorAction SilentlyContinue | Remove-NetFirewallRule");
        // Sperrregeln, die die Windows-Sicherheitsabfrage beim Abbrechen für genau diese App angelegt hat.
        sb.AppendLine("  if ($exe) {");
        sb.AppendLine("    Get-NetFirewallApplicationFilter -Program $exe -ErrorAction SilentlyContinue | Get-NetFirewallRule |");
        sb.AppendLine("      Where-Object { $_.Direction -eq 'Inbound' -and $_.Action -eq 'Block' } | Remove-NetFirewallRule");
        sb.AppendLine("  }");
        sb.AppendLine($"  New-NetFirewallRule -DisplayName {Q(PortRuleName(port))} -Group $group -Direction Inbound -Action Allow " +
                      $"-Protocol TCP -LocalPort {port} -RemoteAddress LocalSubnet -Profile Any | Out-Null");
        sb.AppendLine("  if ($exe) {");
        sb.AppendLine($"    New-NetFirewallRule -DisplayName {Q($"Media Recorder Download-Server (App, TCP {port})")} -Group $group " +
                      $"-Direction Inbound -Action Allow -Program $exe -Protocol TCP -LocalPort {port} -RemoteAddress LocalSubnet -Profile Any | Out-Null");
        sb.AppendLine("  }");
        sb.AppendLine("  exit 0");
        sb.AppendLine("} catch { exit 1 }");
        return sb.ToString();
    }
}
