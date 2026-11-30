using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaRecorder.Core.Devices;
using MediaRecorder.Core.Recording;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace MediaRecorder.App.Services.Recording;

/// <summary>
/// „Formate testen“: probiert jedes Format eines Videogeräts einzeln aus, jeweils in einem eigenen Prozess
/// (dieselbe EXE mit <c>--probe-format</c>). Stürzt dabei der Treiber, der Kameradienst oder Media Foundation ab,
/// trifft es nur diesen Testprozess, nie die App. Pro Format: Gerät öffnen, Format setzen, Bilder zählen und die
/// Bildrate messen, dann eine kurze Testaufnahme ohne Ton.
/// </summary>
public static class FormatProbe
{
    public const string Argument = "--probe-format";
    /// <summary>Formatschlüssel für „nur auflisten“.</summary>
    private const string ListKey = "*";

    /// <summary>Längste Zeit für ein Format, danach wird der Testprozess beendet.</summary>
    private static readonly TimeSpan PerFormatTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    // ================================================================ Teil 1: App (steuert die Tests)

    /// <summary>Fortschritt: erledigt, gesamt, Zeile für die Anzeige.</summary>
    public readonly record struct Progress(int Done, int Total, string Line);

    /// <summary>
    /// Listet die Formate des Geräts (ebenfalls im Testprozess) und testet sie nacheinander. Das Gerät muss vorher
    /// freigegeben sein (exklusiver Zugriff). Wirft nur bei Abbruch nicht; bei Abbruch enthält das Ergebnis nur die
    /// bis dahin getesteten Formate. Lässt sich das Gerät nicht einmal auflisten, steht der Grund in Details.
    /// </summary>
    public static async Task<VideoFormatTestResult> TestAsync(string deviceId, IProgress<Progress>? progress, CancellationToken ct)
    {
        var result = new VideoFormatTestResult { TestedAt = DateTime.Now };
        var exe = Environment.ProcessPath;
        if (exe is null) { result.Details.Add("✗ Programmpfad unbekannt, Test nicht möglich"); return result; }

        progress?.Report(new Progress(0, 0, "Formate des Geräts abfragen …"));
        ErrorReporter.Log(null, $"Formattest: Formate abfragen, Gerät {deviceId}");
        IReadOnlyList<VideoCaptureFormat> formats;
        try
        {
            var (report, exitCode) = await RunChildProcessAsync(exe, deviceId, ListKey, ct);
            formats = (report?.Formats ?? new List<VideoCaptureFormat>())
                .GroupBy(VideoFormatKey.For).Select(g => g.First())
                .OrderByDescending(f => f.Width * f.Height).ThenByDescending(f => f.FrameRate).ThenBy(f => f.IsCompressed)
                .ToList();
            if (formats.Count == 0)
            {
                var (_, reason) = FormatProbeRules.Judge(report, exitCode, 0);
                var line = $"✗ Gerät lässt sich nicht abfragen: {(report?.Finished == true && report.Error is null ? "keine Formate gemeldet" : reason)}";
                result.Details.Add(line);
                ErrorReporter.Log(null, "Formattest " + line);
                return result;
            }
        }
        catch (OperationCanceledException) { return result; }
        catch (Exception ex)
        {
            ErrorReporter.Log(ex, "Formattest: Formate abfragen");
            result.Details.Add("✗ Test nicht startbar: " + ex.Message);
            return result;
        }

        ErrorReporter.Log(null, $"Formattest startet: {formats.Count} Formate, Gerät {deviceId}");
        for (int i = 0; i < formats.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var f = formats[i];
            var key = VideoFormatKey.For(f);
            progress?.Report(new Progress(i, formats.Count, $"Teste {f} …"));

            (bool ok, string reason) verdict;
            try
            {
                var (report, exitCode) = await RunChildProcessAsync(exe, deviceId, key, ct);
                verdict = FormatProbeRules.Judge(report, exitCode, f.FrameRate);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ErrorReporter.Log(ex, $"Formattest {key}");
                verdict = (false, "Test nicht startbar: " + ex.Message);
            }

            (verdict.ok ? result.Working : result.Failed).Add(key);
            var line = $"{(verdict.ok ? "✓" : "✗")} {f}: {verdict.reason}";
            result.Details.Add(line);
            ErrorReporter.Log(null, "Formattest " + line);
            progress?.Report(new Progress(i + 1, formats.Count, line));
        }
        ErrorReporter.Log(null, $"Formattest Ende: {result.Working.Count} funktionieren, {result.Failed.Count} nicht" +
                                (ct.IsCancellationRequested ? " (abgebrochen)" : ""));
        return result;
    }

    /// <summary>Startet einen Testprozess und liest seinen Bericht. exitCode null = Zeitüberschreitung.</summary>
    private static async Task<(FormatProbeReport? Report, int? ExitCode)> RunChildProcessAsync(
        string exe, string deviceId, string key, CancellationToken ct)
    {
        var reportPath = Path.Combine(Path.GetTempPath(), $"mr-probe-{Guid.NewGuid():N}.json");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(Argument);
        psi.ArgumentList.Add(deviceId);
        psi.ArgumentList.Add(key);
        psi.ArgumentList.Add(reportPath);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Testprozess startet nicht");
        int? exitCode = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(PerFormatTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                ct.ThrowIfCancellationRequested(); // Abbruch durch den Benutzer: nicht als Fehler werten
            }
        }

        // Nach dem Ende des Testprozesses braucht der Kameradienst einen Moment, bis das Gerät wieder frei ist.
        await Task.Delay(500, CancellationToken.None);

        FormatProbeReport? report = null;
        try
        {
            if (File.Exists(reportPath))
                report = JsonSerializer.Deserialize<FormatProbeReport>(await File.ReadAllTextAsync(reportPath), Json);
        }
        catch { /* halb geschrieben: wie kein Bericht */ }
        finally { try { File.Delete(reportPath); } catch { } }

        return (report, exitCode);
    }

    // ================================================================ Teil 2: Testprozess

    /// <summary>
    /// Von App.OnLaunched aufgerufen. True = dieser Prozess ist ein Testprozess: kein Fenster öffnen, der Test läuft
    /// im Hintergrund und beendet den Prozess selbst.
    /// </summary>
    public static bool HandleCommandLine(string[] args)
    {
        int i = Array.IndexOf(args, Argument);
        if (i < 0) return false;
        if (args.Length < i + 4) { Environment.Exit(2); return true; }
        string deviceId = args[i + 1], key = args[i + 2], reportPath = args[i + 3];

        // Wachhund: hängt der Treiber, beendet sich der Prozess selbst (die App bricht ohnehin nach 30 s ab).
        var watchdog = new Thread(() => { Thread.Sleep(TimeSpan.FromSeconds(28)); Environment.Exit(3); }) { IsBackground = true };
        watchdog.Start();

        _ = Task.Run(async () =>
        {
            var report = new FormatProbeReport();
            int code;
            try { code = await RunChildAsync(deviceId, key, reportPath, report); }
            catch (Exception ex)
            {
                report.Error = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message.Trim()}";
                report.Finished = true;
                Write(reportPath, report);
                code = 1;
            }
            Environment.Exit(code);
        });
        return true;
    }

    private static async Task<int> RunChildAsync(string deviceId, string key, string reportPath, FormatProbeReport report)
    {
        void Step(string s) { report.Step = s; Write(reportPath, report); }

        Step("Gerät öffnen");
        using var capture = new MediaCapture();
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.Failed += (_, e) => failed.TrySetResult($"Gerät ausgefallen (0x{e.Code:X8}) {e.Message?.Trim()}");
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
        });

        var ctrl = capture.VideoDeviceController;
        if (key == ListKey)
        {
            Step("Formate auflisten");
            report.Formats = ctrl.GetAvailableMediaStreamProperties(MediaStreamType.VideoRecord)
                .OfType<VideoEncodingProperties>()
                .Where(p => p.Width > 0 && p.Height > 0 && p.FrameRate.Denominator > 0)
                .Select(ToFormat)
                .ToList();
            return Finish(null, 0);
        }

        Step("Format setzen");
        var props = ctrl.GetAvailableMediaStreamProperties(MediaStreamType.VideoRecord)
            .OfType<VideoEncodingProperties>()
            .FirstOrDefault(p => p.Width > 0 && p.FrameRate.Denominator > 0 && VideoFormatKey.For(ToFormat(p)) == key);
        if (props is null) return Finish("Format wird vom Gerät nicht mehr angeboten", 2);
        await ctrl.SetMediaStreamPropertiesAsync(MediaStreamType.VideoRecord, props);

        // ---- Bilder zählen
        Step("Bilder empfangen");
        var source = capture.FrameSources.Values.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoRecord
                                                                     && s.Info.SourceKind == MediaFrameSourceKind.Color)
                  ?? capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        if (source is null) return Finish("keine Farbbild-Quelle", 2);

        int frames = 0;
        long first = 0, last = 0;
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var reader = await capture.CreateFrameReaderAsync(source))
        {
            reader.FrameArrived += (r, _) =>
            {
                try { r.TryAcquireLatestFrame()?.Dispose(); } catch { }
                long now = Stopwatch.GetTimestamp();
                if (Interlocked.Increment(ref frames) == 1) { first = now; firstFrame.TrySetResult(); }
                last = now;
            };
            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success) return Finish($"Bildempfang startet nicht ({status})", 1);

            await Task.WhenAny(firstFrame.Task, failed.Task, Task.Delay(TimeSpan.FromSeconds(6)));
            if (failed.Task.IsCompleted) return Finish(failed.Task.Result, 1);
            if (frames == 0) { await StopQuietly(reader); return Finish("keine Bilder nach 6 s", 1); }

            await Task.WhenAny(failed.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            await StopQuietly(reader);
            if (failed.Task.IsCompleted) return Finish(failed.Task.Result, 1);
        }
        report.Frames = frames;
        double seconds = (last - first) / (double)Stopwatch.Frequency;
        report.MeasuredFps = frames > 1 && seconds > 0 ? (frames - 1) / seconds : 0;

        // ---- Kurze Testaufnahme ohne Ton (H.264, wie die normale Aufnahme)
        Step("Testaufnahme");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetTempPath());
        var file = await folder.CreateFileAsync($"mr-probe-{Guid.NewGuid():N}.mp4", CreationCollisionOption.GenerateUniqueName);
        try
        {
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
            profile.Audio = null;
            var recording = await capture.PrepareLowLagRecordToStorageFileAsync(profile, file);
            await recording.StartAsync();
            await Task.WhenAny(failed.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            await recording.FinishAsync();
            if (failed.Task.IsCompleted) return Finish(failed.Task.Result, 1);
            report.RecordedBytes = new FileInfo(file.Path).Length;
        }
        finally
        {
            try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
        }

        return Finish(null, 0);

        int Finish(string? error, int code)
        {
            report.Error = error;
            report.Finished = true;
            report.Step = "fertig";
            Write(reportPath, report);
            return code;
        }
    }

    private static async Task StopQuietly(MediaFrameReader reader)
    {
        try { await reader.StopAsync(); } catch { }
    }

    private static VideoCaptureFormat ToFormat(VideoEncodingProperties p) =>
        new(p.Width, p.Height, (double)p.FrameRate.Numerator / p.FrameRate.Denominator,
            MediaCaptureRecordingBackend.NormalizeSubtype(p.Subtype));

    private static void Write(string path, FormatProbeReport report)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(report, Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* Bericht ist nur Hilfe; der Test selbst darf daran nicht scheitern */ }
    }
}
