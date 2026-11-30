using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaRecorder.App.Services;

/// <summary>
/// Zentrale Fehlerbehandlung: schreibt in %LOCALAPPDATA%\MediaRecorder\logs\app-JJJJ-MM-TT.log
/// und zeigt dem Benutzer eine Meldung, statt die App abstürzen zu lassen.
/// Thread-sicher, darf aus beliebigen Threads aufgerufen werden.
/// </summary>
public static class ErrorReporter
{
    private static readonly object LogLock = new();
    private static DispatcherQueue? _ui;
    private static int _dialogOpen;

    /// <summary>
    /// Als MSIX-Paket liegt das Protokoll im Paketordner (%LOCALAPPDATA%\Packages\MediaRecorder.App_…\LocalState\logs),
    /// sonst unter %LOCALAPPDATA%\MediaRecorder\logs.
    /// </summary>
    public static string LogFolder { get; } = ResolveLogFolder();

    private static string ResolveLogFolder()
    {
        try
        {
            return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "logs");
        }
        catch
        {
            // Ohne Paketidentität (unpackaged) wirft ApplicationData.Current.
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaRecorder", "logs");
        }
    }

    public static string CurrentLogFile => Path.Combine(LogFolder, $"app-{DateTime.Now:yyyy-MM-dd}.log");

    /// <summary>Einmal beim Start auf dem UI-Thread aufrufen.</summary>
    public static void Initialize(DispatcherQueue ui) => _ui = ui;

    public static void Log(Exception? ex, string context)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(LogFolder);
                File.AppendAllText(CurrentLogFile,
                    $"[{DateTime.Now:HH:mm:ss.fff}] [T{Environment.CurrentManagedThreadId}] {context}{Environment.NewLine}" +
                    (ex is null ? "" : ex + Environment.NewLine) + Environment.NewLine);
            }
        }
        catch { /* Logging darf nie selbst einen Fehler auslösen */ }
        System.Diagnostics.Debug.WriteLine($"{context}: {ex}");
    }

    /// <summary>Protokolliert und zeigt eine Meldung im UI (höchstens ein Dialog gleichzeitig).</summary>
    public static void Report(Exception? ex, string context, string? userMessage = null)
    {
        Log(ex, context);
        var ui = _ui;
        if (ui is null) return;

        var text = userMessage ?? ex?.Message ?? context;
        ui.TryEnqueue(async () =>
        {
            if (Interlocked.Exchange(ref _dialogOpen, 1) == 1) return;
            try
            {
                var root = App.MainWindow?.Content?.XamlRoot;
                if (root is null) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = "Ein Fehler ist aufgetreten",
                    Content = new TextBlock
                    {
                        Text = $"{text}\n\nDie App läuft weiter. Details stehen im Protokoll:\n{CurrentLogFile}",
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    },
                    CloseButtonText = "OK",
                    RequestedTheme = ElementTheme.Dark,
                };
                await dialog.ShowAsync();
            }
            catch (Exception dialogEx)
            {
                Log(dialogEx, "Fehlerdialog konnte nicht angezeigt werden");
            }
            finally
            {
                Interlocked.Exchange(ref _dialogOpen, 0);
            }
        });
    }

    // ------------------------------------------------------------ Absturzspuren

    private static readonly object MarkerLock = new();
    private static string MarkerFile => Path.Combine(LogFolder, "session.marker");

    /// <summary>True, wenn der vorige Programmlauf nicht sauber beendet wurde (nativer Absturz o. ä.).</summary>
    public static bool PreviousSessionCrashed { get; private set; }

    /// <summary>Letzter mit <see cref="Step"/> gemeldeter Schritt des abgestürzten Laufs.</summary>
    public static string? PreviousCrashStep { get; private set; }

    /// <summary>
    /// Protokolliert einen Arbeitsschritt und merkt ihn sich in einer Markerdatei. Stürzt die App nativ ab
    /// (dann hilft kein try/catch), steht beim nächsten Start dort, wobei es passiert ist.
    /// </summary>
    public static void Step(string step)
    {
        Log(null, "› " + step);
        try
        {
            lock (MarkerLock)
            {
                Directory.CreateDirectory(LogFolder);
                File.WriteAllText(MarkerFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}\n{step}");
            }
        }
        catch { }
    }

    /// <summary>Beim Start: Absturz des vorigen Laufs erkennen und Windows-Fehlerberichte dazu ins Protokoll holen.</summary>
    public static void BeginSession()
    {
        try
        {
            if (File.Exists(MarkerFile))
            {
                var lines = File.ReadAllLines(MarkerFile);
                PreviousSessionCrashed = true;
                PreviousCrashStep = lines.Length > 1 ? lines[1] : null;
                Log(null, $"ACHTUNG: Der vorige Lauf endete unerwartet ({(lines.Length > 0 ? lines[0] : "?")}). " +
                          $"Letzter Schritt: {PreviousCrashStep ?? "unbekannt"}");
                _ = Task.Run(LogWindowsCrashReports);
            }
        }
        catch (Exception ex) { Log(ex, "Absturzmarker lesen"); }
        Step("App gestartet " + AppVersion.Display);
    }

    /// <summary>Beim sauberen Beenden aufrufen.</summary>
    public static void EndSession()
    {
        Log(null, "App sauber beendet");
        try { lock (MarkerLock) File.Delete(MarkerFile); } catch { }
    }

    /// <summary>
    /// Liest die letzten Einträge von "Application Error", ".NET Runtime" und "Windows Error Reporting" aus dem
    /// Ereignisprotokoll (24 h), die MediaRecorder betreffen. Dort stehen fehlerhaftes Modul und Ausnahmecode
    /// eines nativen Absturzes.
    /// </summary>
    private static void LogWindowsCrashReports()
    {
        try
        {
            const string query = "*[System[(Provider[@Name='Application Error'] or Provider[@Name='.NET Runtime'] " +
                                 "or Provider[@Name='Windows Error Reporting']) and TimeCreated[timediff(@SystemTime) <= 86400000]]]";
            var psi = new System.Diagnostics.ProcessStartInfo("wevtutil.exe",
                $"qe Application /c:15 /rd:true /f:text /q:\"{query}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return;
            var outTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } Log(null, "Ereignisprotokoll: Zeitüberschreitung"); return; }
            var text = outTask.Result;
            var events = text.Split("Event[", StringSplitOptions.RemoveEmptyEntries)
                             .Where(e => e.Contains("MediaRecorder", StringComparison.OrdinalIgnoreCase))
                             .Take(5)
                             .ToList();
            Log(null, events.Count == 0
                ? "Ereignisprotokoll: kein Windows-Fehlerbericht zu MediaRecorder in den letzten 24 h"
                : "Ereignisprotokoll (Windows-Fehlerberichte zu MediaRecorder):\n" +
                  string.Join("\n", events.Select(e => "Event[" + e.Trim())));
        }
        catch (Exception ex) { Log(ex, "Ereignisprotokoll lesen"); }
    }

    private static int _firstChanceCount;

    /// <summary>Registriert die globalen Handler. Aus dem App-Konstruktor aufrufen.</summary>
    public static void RegisterGlobalHandlers(Application app)
    {
        app.UnhandledException += (_, e) =>
        {
            // Nicht beenden: eine laufende Aufnahme soll weiterlaufen.
            e.Handled = true;
            Report(e.Exception, "Unbehandelter UI-Fehler: " + e.Message);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            Report(e.Exception.Flatten().InnerException ?? e.Exception, "Unbeobachteter Task-Fehler");
        };

        // Auch abgefangene Fehler aus Windows-Komponenten mitschreiben (höchstens 200 pro Lauf): Sie gehen einem
        // Absturz oft voraus und landen sonst nirgends.
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            var ex = e.Exception;
            if (ex is not (System.Runtime.InteropServices.COMException or MissingMethodException or InvalidCastException
                           or AccessViolationException or System.Runtime.InteropServices.SEHException or UnauthorizedAccessException))
                return;
            if (Interlocked.Increment(ref _firstChanceCount) > 200) return;
            Log(null, $"(abgefangen) {ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message.Trim()}\n{new System.Diagnostics.StackTrace(1, false)}");
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Hier kann der Prozess nicht mehr gerettet werden, aber die Ursache landet im Protokoll.
            Log(e.ExceptionObject as Exception, $"Fataler Fehler (IsTerminating={e.IsTerminating})");
        };
    }
}
