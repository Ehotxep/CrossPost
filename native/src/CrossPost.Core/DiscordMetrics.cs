using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public readonly record struct DiscordMeasurement(MetricValues? Values = null, bool RateLimited = false);

public sealed partial class DiscordClient
{
    public async Task<DiscordMeasurement> ReadMetricsAsync(Publication publication, CancellationToken ct)
    {
        if (publication is not { Demo: false, Platform: "discord", Delivery.State: DeliveryState.Sent } ||
            publication.BotId != endpoint.Id || publication.Delivery.ChatId != expectedChannel ||
            publication.Delivery.RemoteMessageId is not { } message || !Regex.IsMatch(message, @"\A[1-9][0-9]{0,31}\z"))
            return default;

        try
        {
            using var response = await http.GetAsync(new Uri(endpoint.Uri + "/messages/" + message), ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return new(RateLimited: true);
            if (!response.IsSuccessStatusCode) return default;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (ReadId(root, "id") != message || ReadId(root, "channel_id") != expectedChannel ||
                root.TryGetProperty("webhook_id", out _) && ReadId(root, "webhook_id") != endpoint.Id)
                return default;
            if (!root.TryGetProperty("reactions", out var reactions) || reactions.ValueKind != JsonValueKind.Array)
                return default;

            long total = 0;
            foreach (var reaction in reactions.EnumerateArray())
            {
                if (reaction.ValueKind != JsonValueKind.Object || !reaction.TryGetProperty("count", out var count) ||
                    count.ValueKind != JsonValueKind.Number || !count.TryGetInt64(out var value) || value < 0 || value > long.MaxValue - total)
                    return default;
                total += value;
            }
            return new(new MetricValues(Reactions: total));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return default; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { return default; }
    }
}
