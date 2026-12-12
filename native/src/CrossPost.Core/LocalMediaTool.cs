using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace CrossPost.Core;

public static class LocalMediaTool
{
    public static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, CancellationToken ct,
        string? workingDirectory = null, Action<string>? onOutput = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Resolve(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception) { throw new InvalidOperationException($"Не удалось запустить {Path.GetFileName(executable)}. Проверьте установку."); }
        var output = onOutput is null ? process.StandardOutput.ReadToEndAsync() : ReadOutputAsync(process.StandardOutput, onOutput);
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        await errors;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} завершился с кодом {process.ExitCode}. Проверьте файл и установку инструмента.");
        return await output;
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, Action<string> onOutput)
    {
        var output = new System.Text.StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            output.AppendLine(line);
            onOutput(line);
        }
        return output.ToString();
    }

    public static async Task CheckAsync(string executable, string[] arguments, string failure, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { await RunAsync(executable, arguments, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException(failure + " Проверка заняла больше 20 секунд."); }
        catch (InvalidOperationException) { throw new InvalidOperationException(failure); }
    }

    private static string Resolve(string executable)
    {
        if (Path.IsPathFullyQualified(executable))
        {
            if (!File.Exists(executable)) throw new InvalidOperationException($"Файл {Path.GetFileName(executable)} не найден. Проверьте путь в настройках.");
            return executable;
        }
        var name = OperatingSystem.IsWindows() ? executable + ".exe" : executable;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var folder = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder)) continue;
            var candidate = Path.Combine(folder, name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException($"{name} не найден в PATH. Проверьте установку.");
    }

    public static async Task<string> PrepareVideoAsync(string source, string folder, IReadOnlyCollection<string> destinations, CancellationToken ct)
    {
        await CheckAsync("ffmpeg", ["-version"], "FFmpeg недоступен. Проверьте установку и PATH.", ct);
        await CheckAsync("ffprobe", ["-version"], "FFprobe недоступен. Проверьте установку и PATH.", ct);
        var durationText = await RunAsync("ffprobe", ["-v", "error", "-protocol_whitelist", "file", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", source], ct);
        if (!double.TryParse(durationText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds) || seconds <= 0)
            throw new InvalidOperationException("FFprobe не смог определить длительность видео.");
        if (destinations.Contains("bluesky") && seconds > 180)
            throw new InvalidOperationException("Bluesky: видео должно быть не длиннее 180 секунд.");
        var limit = destinations.Min(PublishLimits.Video);
        var bitrate = (int)Math.Clamp(limit * 7d / seconds - 96_000, 40_000, 4_000_000);
        Directory.CreateDirectory(folder);
        var output = Path.Combine(folder, Path.GetFileNameWithoutExtension(source) + ".mp4");
        try
        {
            var rate = bitrate.ToString(CultureInfo.InvariantCulture);
            await RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-protocol_whitelist", "file", "-i", source,
                "-map", "0:v:0", "-map", "0:a:0?", "-vf", "scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
                "-c:a", "aac", "-b:a", "96k", "-movflags", "+faststart", output], ct);
            foreach (var destination in destinations) new Draft(ImagePath: output).Validate(destination);
            return output;
        }
        catch
        {
            File.Delete(output);
            throw;
        }
    }
}
