using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MediaRecorder.App.Services.Recording;

/// <summary>
/// Ursachenforschung, wenn ein eigener Effekt (Kompressor, LUT, Clip-Effekte) nicht aktiviert werden kann.
///
/// Media Foundation meldet jeden Aktivierungsfehler nur pauschal ("Failed to activate video effect",
/// oft 0x80040150). Die eigentliche Ursache liefert erst ein direkter Aufruf von RoGetActivationFactory,
/// der genau den Weg geht, den auch Media Foundation nimmt: Paketregistrierung → WinRT.Host.dll →
/// .NET-Hosting (hostfxr) → MediaRecorder.Effects.dll. Das Ergebnis landet einmal pro Programmstart
/// ausführlich im Protokoll; die Oberfläche bekommt eine verständliche Kurzfassung.
/// </summary>
public static class EffectDiagnostics
{
    private static int _reported;
    private static string? _summary;

    /// <summary>
    /// Nach einem fehlgeschlagenen Einbinden aufrufen. Schreibt beim ersten Mal den vollständigen Bericht ins
    /// Protokoll und gibt eine Meldung für die Oberfläche zurück. Wirft nie.
    /// </summary>
    public static string Describe(string classId, Exception ex)
    {
        try
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0)
                _summary = RunReport(classId);
        }
        catch (Exception diagEx)
        {
            ErrorReporter.Log(diagEx, "Effekt-Diagnose");
        }
        return _summary is null ? ex.Message : $"{_summary} ({ex.Message.Trim()})";
    }

    private static string? RunReport(string classId)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Effekt-Diagnose (einmal pro Programmstart):");
        sb.AppendLine($"  Windows: {Environment.OSVersion.VersionString}, 64 Bit: {Environment.Is64BitProcess}");
        sb.AppendLine($"  .NET im Prozess: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"  .NET-Verzeichnis: {System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()}" +
                      $" (self-contained: {(File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll")) ? "ja, Effekte laufen dann in einer zweiten Laufzeit" : "nein")})");
        sb.AppendLine($"  Paket: {(EffectRegistration.IsPackaged ? "ja" : "nein")}, Programmordner: {AppContext.BaseDirectory}");

        foreach (var file in new[] { "WinRT.Host.dll", "WinRT.Host.Shim.dll", "WinRT.Host.runtimeconfig.json",
                                     "MediaRecorder.Effects.dll", "MediaRecorder.Effects.winmd", "WinRT.Runtime.dll",
                                     "hostfxr.dll", "hostpolicy.dll", "coreclr.dll" })
        {
            sb.AppendLine($"  {file}: {(File.Exists(Path.Combine(AppContext.BaseDirectory, file)) ? "vorhanden" : "FEHLT")}");
        }

        var runtimes = GlobalNetRuntimes();
        sb.AppendLine($"  Installierte .NET-Laufzeiten (für WinRT.Host.dll): {(runtimes.Length == 0 ? "keine" : string.Join(", ", runtimes))}");
        sb.AppendLine($"  DOTNET_ROOT: {Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "(nicht gesetzt)"}");

        int hr = ProbeActivation(classId, out var probeMessage);
        sb.AppendLine($"  RoGetActivationFactory({classId}): 0x{hr:X8} {probeMessage}");

        string? summary = (uint)hr switch
        {
            0 => null, // Aktivierung selbst klappt, Problem liegt in Media Foundation
            0x80008083 or 0x80008096 or 0x8000809C => // hostfxr fehlt, Framework fehlt, Framework zu alt
                "Für die Effekte fehlt auf diesem Rechner die .NET-8-Laufzeit (x64). Die App läuft trotzdem, " +
                "Kompressor und LUT wirken dann aber nicht auf die Aufnahme",
            var x when (x & 0xFFFFFF00) == 0x80008000 =>
                $".NET-Hosting für die Effekte fehlgeschlagen (0x{hr:X8})",
            0x80040154 or 0x80040150 =>
                "Die Effekte sind in diesem Windows nicht registriert (Paketregistrierung nicht wirksam)",
            0x8007007E or 0x80070002 =>
                "Effekt-Dateien fehlen im Programmordner",
            _ => null,
        };
        sb.AppendLine($"  Ergebnis: {summary ?? "keine eindeutige Ursache"}");
        ErrorReporter.Log(null, sb.ToString().TrimEnd());
        return summary;
    }

    /// <summary>Global installierte Microsoft.NETCore.App-Versionen (dort sucht WinRT.Host.dll die Laufzeit).</summary>
    private static string[] GlobalNetRuntimes()
    {
        try
        {
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (string.IsNullOrEmpty(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            var dir = Path.Combine(root, "shared", "Microsoft.NETCore.App");
            return Directory.Exists(dir)
                ? Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>().ToArray()
                : [];
        }
        catch
        {
            return [];
        }
    }

    // ------------------------------------------------------------------ direkter Aktivierungsversuch

    private static readonly Guid IID_IActivationFactory = new("00000035-0000-0000-C000-000000000046");

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string source, int length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private static int ProbeActivation(string classId, out string message)
    {
        message = "";
        IntPtr hstr = IntPtr.Zero, factory = IntPtr.Zero;
        try
        {
            int hr = WindowsCreateString(classId, classId.Length, out hstr);
            if (hr < 0) { message = "(HSTRING nicht erzeugt)"; return hr; }
            var iid = IID_IActivationFactory;
            hr = RoGetActivationFactory(hstr, ref iid, out factory);
            if (hr < 0)
                message = Marshal.GetExceptionForHR(hr)?.Message?.Trim() ?? "";
            else
                message = "OK";
            return hr;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return ex.HResult;
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }
}
