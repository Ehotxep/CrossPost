using System.Net.Http;
using System.IO;
using System.Windows;
using CrossPost.Core;
using Microsoft.Data.Sqlite;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunLibrarySmokeAsync()
    {
        var sourcePath = Path.Combine(App.DataFolder, "library-smoke-source.db");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ToString()))
        {
            await database.OpenAsync(); using var command = database.CreateCommand();
            command.CommandText = """
                CREATE TABLE posts(id INTEGER PRIMARY KEY,platform TEXT,chat_id TEXT,msg_id INTEGER,date_utc TEXT,text TEXT,views INTEGER,updated_at TEXT);
                INSERT INTO posts VALUES(1,'telegram','-100999',7001,'2026-11-01T00:00:00Z','Old',100,'2026-11-03T00:00:00Z'),
                                        (2,'telegram','-100999',7002,'2026-11-02T00:00:00Z','New',30,'2026-11-03T00:00:00Z');
                """;
            await command.ExecuteNonQueryAsync();
        }
        await Task.Run(() => new LegacyImporter(_store).ImportAsync(sourcePath));
        _libraryMonth = new(2026, 11, 1); await LoadLibraryAsync(); SwitchView(LibraryView);
        Width = 850; Height = 650; UpdateLayout();
        if (!CalendarDays.IsVisible || WorkList.IsVisible) throw new InvalidOperationException("Expected calendar as initial view");
        ListMode.IsChecked = true; UpdateLayout();
        if (CalendarDays.IsVisible || !WorkList.IsVisible) throw new InvalidOperationException("List toggle did not switch views");
        if (WorkList.Items.Count != 2 || CalendarDays.Items.Count != 42 || WorkList.ActualHeight < 60)
            throw new InvalidOperationException("Calendar/list layout or imported work visibility failed");
        var rows = WorkList.Items.Cast<WorkRow>().ToArray();
        foreach (var row in rows) WorkList.SelectedItems.Add(row);
        if (string.IsNullOrWhiteSpace(WorkDetails.Text)) throw new InvalidOperationException("Publication selection details missing");
        await _store.GroupWorksAsync(rows.Select(row => row.Id).ToArray(), false); await LoadLibraryAsync();
        CalendarMode.IsChecked = true;
        SwitchView(LibraryStatsView); UpdateLayout();
        if (WorkList.Items.Count != 1 || TotalsList.Items.Count != 1 || TotalsList.Items[0] is not TotalsRow { Value.Views: 30, Publications: 1 })
            throw new InvalidOperationException("Merged work statistics use an older/summed publication");
        var joined = (WorkRow)WorkList.Items[0];
        await _store.GroupWorksAsync([joined.Id], true); await LoadLibraryAsync();
        if (WorkList.Items.Count != 2) throw new InvalidOperationException("Splitting did not restore work list");
        var repeat = await Task.Run(() => new LegacyImporter(_store).ImportAsync(sourcePath));
        if (repeat.Publications != 0 || repeat.Measurements != 0) throw new InvalidOperationException("Repeated UI import duplicated data");
        await RunBlueskyMetricsSmokeAsync();
        await RunDiscordMetricsSmokeAsync();
        Width = 1100; Height = 800; SwitchView(ComposeView);
    }
    private async Task RunBlueskyMetricsSmokeAsync()
    {
        const string did = "did:plc:aaaaaaaaaaaaaaaaaaaaaaaa";
        const string uri = "at://" + did + "/app.bsky.feed.post/3test";
        const string link = "https://bsky.app/profile/stats.bsky.social/post/3test";
        var id = Guid.NewGuid();
        await _store.SavePublicationAsync(new(id, DateTimeOffset.UtcNow, new("Public statistics"), false, did,
            new(DeliveryState.Sent, did, Link: link), "Public statistics", Platform: "bluesky"));
        var handler = new BlueskyMetricsSmokeHandler(did, uri);
        using var http = new HttpClient(handler);
        SwitchView(LibraryStatsView);
        UpdateLayout();
        if (!RefreshBlueskyMetricsButton.IsVisible || !RefreshBlueskyMetricsButton.IsEnabled)
            throw new InvalidOperationException("Bluesky metrics action is unavailable on the statistics screen");
        await UpdateBlueskyMetricsAsync(http, CancellationToken.None);
        var row = TotalsList.Items.Cast<TotalsRow>().Single(item => item.Platform == "bluesky");
        var saved = Library.Latest(await _store.LibraryAsync(), id);
        if (handler.Requests != 2 || saved?.Values is not { Views: null, Reactions: 0, Forwards: 6, Replies: 1 } ||
            row.ViewsLabel != "—" || row.ReactionsLabel != "0 (1/1)" || row.ForwardsLabel != "6 (1/1)" ||
            row.RepliesLabel != "1 (1/1)" || !StatusLabel.Text.Contains("1 из 1", StringComparison.Ordinal))
            throw new InvalidOperationException("Bluesky statistics refresh lost the saved counters or their coverage");
    }

    private async Task RunDiscordMetricsSmokeAsync()
    {
        const string webhook = "https://discord.com/api/webhooks/123/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var id = Guid.NewGuid();
        var previous = _discord;
        _discord = new(false, "123", "456");
        try
        {
            await _store.SavePublicationAsync(new(id, DateTimeOffset.UtcNow, new("Discord statistics"), false, "123",
                new(DeliveryState.Sent, "456", Link: "https://discord.com/channels/789/456/42", RemoteMessageId: "42"),
                "Discord statistics", Platform: "discord"));
            using var http = new HttpClient(new DiscordMetricsSmokeHandler());
            if (!RefreshDiscordMetricsButton.IsVisible)
                throw new InvalidOperationException("Discord reactions action is unavailable on the statistics screen");
            await UpdateDiscordMetricsAsync(http, _ => webhook, CancellationToken.None);
            var row = TotalsList.Items.Cast<TotalsRow>().Single(item => item.Platform == "discord");
            var saved = Library.Latest(await _store.LibraryAsync(), id);
            if (row.ReactionsLabel != "4 (1/1)" || row.ViewsLabel != "—" ||
                saved is not { Source: "discord-webhook", Values: { Reactions: 4, Views: null } })
                throw new InvalidOperationException("Discord statistics refresh lost saved reactions or fabricated views");
        }
        finally { _discord = previous; }
    }

    private sealed class DiscordMetricsSmokeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { Host: "discord.com" } uri ||
                !uri.AbsolutePath.EndsWith("/messages/42", StringComparison.Ordinal) || request.Method != HttpMethod.Get)
                throw new InvalidOperationException("Unexpected Discord metrics request");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"42","channel_id":"456","webhook_id":"123","reactions":[{"count":4}]}""")
            });
        }
    }

    private sealed class BlueskyMetricsSmokeHandler(string did, string uri) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { Scheme: "https" } address ||
                request.Headers.Authorization is not null || request.Method != HttpMethod.Get)
                throw new InvalidOperationException("Bluesky statistics request left the public API");
            object data = (++Requests, address.Host, address.AbsolutePath, Uri.UnescapeDataString(address.Query)) switch
            {
                (1, "bsky.social", "/xrpc/com.atproto.identity.resolveHandle", "?handle=stats.bsky.social") => new { did },
                (2, "public.api.bsky.app", "/xrpc/app.bsky.feed.getPosts", var query) when query == "?uris=" + uri =>
                    new { posts = new[] { new { uri, likeCount = 0, repostCount = 4, quoteCount = 2, replyCount = 1 } } },
                _ => throw new InvalidOperationException("Unexpected Bluesky statistics request")
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(data)) });
        }
    }

}
