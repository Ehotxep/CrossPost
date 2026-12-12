using System.Text.Json;

namespace CrossPost.Core;

public static class ManagedTagger
{
    private const string Revision = "9a3c1702c5139baad0edd5f0dba4c639ac32f1b3";
    private const string SourceBase = "https://raw.githubusercontent.com/Ehotxep/CrossPost/" + Revision + "/";
    private static readonly string[] Modules = ["app/paths.py", "app/subproc.py", "app/tagger/jtp.py", "app/tagger/gpu.py", "app/tagger/remote.py", "app/tagger/serve.py"];
    private const string ResultPrefix = "CROSSPOST_JTP=";
    private const string Installer = """
        import json, os, sys
        sys.path.insert(0, sys.argv[1])
        os.environ['CROSSPOST_DATA'] = sys.argv[2]
        def emit(**values):
            print('CROSSPOST_JTP=' + json.dumps(values), flush=True)
        try:
            from app.tagger import jtp
            allow_cpu = sys.argv[3] == 'cpu'
            if allow_cpu and jtp.gpu_choice().get('build') is None:
                from app.tagger import gpu
                jtp.gpu_choice = lambda: gpu.choose({'nvidia': False})
            jtp.install(lambda progress=None, **_: emit(progress=progress), allow_cpu=allow_cpu)
            result = jtp.torch_info() or {}
            gpu_ready = result.get('available') and result.get('works', True)
            if not gpu_ready and not allow_cpu:
                raise RuntimeError('JTP не подтвердил работу видеокарты. Проверьте драйвер или разрешите работу на процессоре.')
            emit(ready=True, device='GPU' if gpu_ready else 'CPU')
        except Exception as error:
            emit(ready=False, message=(str(error).splitlines() or [type(error).__name__])[0][:300])
        """;

    public static async Task<(TaggerSettings Settings, string Device)> InstallAsync(HttpClient http, string basePython,
        string directory, bool allowCpu, IProgress<string>? progress, CancellationToken ct)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        using var installLock = OpenInstallLock(directory);
        var source = Path.Combine(directory, "source-" + Revision);
        await PrepareSourceAsync(http, source, ct);
        var environment = Path.Combine(directory, "python");
        var python = Path.Combine(environment, OperatingSystem.IsWindows() ? "Scripts/python.exe" : "bin/python");
        var ready = Path.Combine(environment, "crosspost-venv-ready");
        if (!File.Exists(python) || !File.Exists(ready))
        {
            await LocalMediaTool.CheckAsync(basePython, ["-I", "-c", "import venv"],
                "Для установки JTP выберите Python с модулем venv.", ct);
            progress?.Report("Создаю окружение Python для JTP…");
            await LocalMediaTool.RunAsync(basePython, ["-I", "-m", "venv", environment], ct);
            await LocalMediaTool.RunAsync(python, ["-I", "-m", "pip", "--disable-pip-version-check", "install", "requests"], ct);
            await File.WriteAllTextAsync(ready, "ready", ct);
        }

        var data = Path.Combine(directory, "data");
        progress?.Report("Проверяю зависимости и модель JTP…");
        var output = await LocalMediaTool.RunAsync(python, ["-I", "-u", "-c", Installer, source, data, allowCpu ? "cpu" : "gpu"],
            ct, source, line => Report(line, progress));
        var last = output.Split('\n').LastOrDefault(line => line.StartsWith(ResultPrefix, StringComparison.Ordinal));
        if (last is null) throw new InvalidOperationException("Установка JTP не вернула результат.");
        using var json = JsonDocument.Parse(last[ResultPrefix.Length..]);
        if (!json.RootElement.GetProperty("ready").GetBoolean())
            throw new InvalidOperationException(json.RootElement.GetProperty("message").GetString() ?? "Установка JTP не завершилась.");
        return (new(python, source, data, Isolated: true), json.RootElement.GetProperty("device").GetString() ?? "CPU");
    }

    private static FileStream OpenInstallLock(string directory)
    {
        try { return new FileStream(Path.Combine(directory, "install.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException error) { throw new InvalidOperationException("Окружение JTP занято. Дождитесь завершения другой установки.", error); }
    }

    internal static async Task PrepareSourceAsync(HttpClient http, string source, CancellationToken ct)
    {
        var marker = Path.Combine(source, "crosspost-source-ready");
        if (File.Exists(marker) && Modules.All(relative => File.Exists(Path.Combine(source, relative)))) return;
        var staging = source + "-" + Guid.NewGuid().ToString("N");
        try
        {
            foreach (var relative in Modules)
            {
                var path = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var bytes = await http.GetByteArrayAsync(SourceBase + relative, ct);
                await File.WriteAllBytesAsync(path, bytes, ct);
            }
            // The isolated runtime only needs the JTP modules, without the Python application's startup code.
            await File.WriteAllTextAsync(Path.Combine(staging, "app", "__init__.py"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(staging, "app", "tagger", "__init__.py"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(staging, "crosspost-source-ready"), Revision, ct);
            if (Directory.Exists(source)) Directory.Delete(source, true);
            Directory.Move(staging, source);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private static void Report(string line, IProgress<string>? progress)
    {
        if (progress is null || !line.StartsWith(ResultPrefix, StringComparison.Ordinal)) return;
        try
        {
            using var json = JsonDocument.Parse(line[ResultPrefix.Length..]);
            if (!json.RootElement.TryGetProperty("progress", out var value) || value.ValueKind != JsonValueKind.Number) return;
            var fraction = value.GetDouble();
            var phase = fraction switch { < 0.55 => "PyTorch", < 0.6 => "зависимости JTP", < 0.97 => "загрузка модели JTP", _ => "проверка модели JTP" };
            progress.Report($"Установка JTP · {phase} · {fraction:P0}");
        }
        catch (JsonException) { }
    }
}
