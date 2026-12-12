using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

// Only timings and fixed result codes cross the process boundary. URLs can contain credentials.
public sealed class QueueRequestHandler(Store store, Guid id, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await store.RecordRequestAsync(id, DateTimeOffset.UtcNow, null);
        string result = "Прервано";
        try
        {
            var response = await base.SendAsync(request, ct);
            // Queue clients consume full JSON responses. Keep the timer active through the body.
            try { await response.Content.LoadIntoBufferAsync(ct); }
            catch { response.Dispose(); throw; }
            result = $"HTTP {(int)response.StatusCode}";
            return response;
        }
        catch (HttpRequestException error)
        {
            result = error.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Ошибка DNS",
                HttpRequestError.SecureConnectionError => "Ошибка TLS",
                _ => "Ошибка соединения"
            };
            throw;
        }
        catch (IOException)
        {
            result = "Ошибка соединения";
            throw;
        }
        catch (OperationCanceledException)
        {
            result = "Отмена или тайм-аут";
            throw;
        }
        finally { await store.RecordRequestAsync(id, null, result); }
    }
}

public sealed partial class Store
{
    internal async Task RecordRequestAsync(Guid id, DateTimeOffset? started, string? result)
    {
        try
        {
            using var connection = await OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE queue SET json=json_set(json,'$.RequestStartedAt',$start,'$.NetworkResult',$result)
                WHERE id=$id AND state=$running
                """;
            command.Parameters.AddWithValue("$start", (object?)started?.ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
            command.Parameters.AddWithValue("$id", id.ToString());
            command.Parameters.AddWithValue("$running", (int)QueueState.Running);
            await command.ExecuteNonQueryAsync();
        }
        catch (SqliteException) { /* Optional timings must never turn a confirmed response into a failure. */ }
    }

    public async Task<string> JournalTimingAsync(Guid id)
    {
        using var connection = await OpenAsync();
        var job = await ReadQueueRowAsync(connection, null, id);
        if (job?.StartedAt is not { } start) return "";
        if (job.State == QueueState.Running) return await QueueProgressAsync(job, DateTimeOffset.UtcNow);
        if (job.FinishedAt is not { } end) return "";
        return $"Длительность {Elapsed(start, end)}" + (job.NetworkResult is null ? "" : " · Последний запрос: " + job.NetworkResult);
    }

    public async Task<string> QueueProgressAsync(ScheduledPost job, DateTimeOffset now)
    {
        if (job.State != QueueState.Running || job.StartedAt is not { } start) return "";
        var events = await PublicationEventsAsync(job.Id);
        var latest = events.LastOrDefault();
        var stage = latest?.Message ?? "Проверка подключения";
        if (stage == "Началась отправка." && BrowserDestination.Supports(job.Options.Platform))
            stage = "Ожидание браузера и подготовка формы";
        var timing = $"Всего {Elapsed(start, now)} · {stage} ({Elapsed(latest?.At ?? start, now)})";
        if (job.RequestStartedAt is { } request)
            return timing + $" · Отправка запроса и ожидание ответа {Elapsed(request, now)}";
        return job.NetworkResult is null ? timing : timing + " · " + job.NetworkResult;
    }

    public static string Elapsed(DateTimeOffset from, DateTimeOffset to)
    {
        var span = to > from ? to - from : TimeSpan.Zero;
        return $"{(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
    }

    public async Task<string> ExportDiagnosticsAsync(string version)
    {
        // Rebuild the report from an allowlist. Never copy raw errors, paths, text or account IDs.
        using var connection = await OpenAsync();
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT q.json, p.json FROM queue q LEFT JOIN publications p ON p.id=q.id
            UNION ALL SELECT NULL, p.json FROM publications p WHERE NOT EXISTS (SELECT 1 FROM queue q WHERE q.id=p.id)
            """;
        using var reader = await query.ExecuteReaderAsync();
        var rows = new List<object>();
        while (await reader.ReadAsync())
        {
            var job = reader.IsDBNull(0) ? null : JsonSerializer.Deserialize<ScheduledPost>(reader.GetString(0));
            var post = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<Publication>(reader.GetString(1));
            var network = job?.NetworkResult;
            rows.Add(new
            {
                Platform = PublishLimits.Name(post?.Platform ?? job!.Options.Platform),
                At = (post?.Created ?? job!.Created).UtcDateTime,
                Demo = post?.Demo ?? job!.Options.Demo,
                Queue = job?.State.ToString(), Delivery = post?.Delivery.State.ToString(),
                Png = post?.Delivery.TelegramOriginals?.State.ToString(),
                PendingReplacement = post?.PendingMediaPath != null,
                DurationSeconds = (long?)(job?.FinishedAt - job?.StartedAt)?.TotalSeconds,
                Network = network is "Ошибка DNS" or "Ошибка TLS" or "Ошибка соединения" or "Отмена или тайм-аут" or "Прервано" ||
                    Regex.IsMatch(network ?? "", @"\AHTTP [1-5][0-9]{2}\z") ? network : null
            });
        }
        return JsonSerializer.Serialize(new { Version = version, Records = rows }, new JsonSerializerOptions { WriteIndented = true });
    }
}
