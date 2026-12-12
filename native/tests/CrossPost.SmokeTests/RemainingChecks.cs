using CrossPost.Core;

internal static class RemainingChecks
{
    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Unexpected migration result.");
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("MTProto resumes only confirmed file parts and matches replies and counters", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-mt-");
            try
            {
                var settings = new TelegramMtSettings(123, new string('a', 32), new string('1', 64), Guid.NewGuid().ToString("N"), true);
                var mt = new TelegramMt(settings, folder.FullName);
                // Exercise WTelegram's actual session initialization, without opening a connection.
                await using (var bot = mt.Open("bot-123"))
                await using (var user = mt.Open("metrics"))
                    Check(!ReferenceEquals(bot, user));
                var path = Path.Combine(folder.FullName, "sample.png");
                await File.WriteAllBytesAsync(path, new byte[TelegramParts.Block + 10]);
                long file = 0;
                var calls = 0;
                try
                {
                    await TelegramParts.UploadAsync(folder.FullName, "123", path, (id, n, total, bytes, big) =>
                    {
                        Check(!big && total == 2 && n == calls++ && bytes.Length == (n == 0 ? TelegramParts.Block : 10));
                        if (n == 1) throw new OperationCanceledException();
                        file = id;
                        return Task.FromResult(true);
                    }, default);
                    throw new Exception("Missing cancellation");
                }
                catch (OperationCanceledException) { }
                var upload = await TelegramParts.UploadAsync(folder.FullName, "123", path, (id, n, total, bytes, big) =>
                {
                    Check(file == id && n == 1);
                    calls++;
                    return Task.FromResult(true);
                }, default);
                Check(upload is TL.InputFile { parts: 2 } && calls == 3 && !Directory.EnumerateFiles(folder.FullName, "*.parts").Any());
                await TelegramParts.UploadAsync(folder.FullName, "123", path, (_, _, _, _, _) => Task.FromResult(true), default, preload: true);
                var reuse = await TelegramParts.UploadAsync(folder.FullName, "123", path,
                    (_, _, _, _, _) => throw new Exception("Preloaded parts were uploaded again"), default);
                Check(reuse is TL.InputFile { parts: 2 });
            }
            finally { folder.Delete(true); }

            var message = new TL.Message { id = 7, peer_id = new TL.PeerChannel { channel_id = 42 },
                flags = TL.Message.Flags.has_views, views = 29, forwards = 3,
                fwd_from = new TL.MessageFwdHeader { from_id = new TL.PeerChannel { channel_id = 88 }, channel_post = 12 } };
            Check(TelegramMt.MatchesPost(message, "-1000000000042", 7, null));
            Check(!TelegramMt.MatchesPost(message, "-1000000000042", 7, 12));
            message.reply_to = new TL.MessageReplyHeader { reply_to_msg_id = 12, reply_to_top_id = 99 };
            Check(TelegramMt.MatchesPost(message, "-1000000000042", 7, 99));
            Check(!TelegramMt.MatchesPost(message, "-1000000000042", 7, 12));
            Check(!TelegramMt.MatchesPost(message, "-1000000000043", 7, 99));
            var reply = new TL.Updates { updates = [new TL.UpdateMessageID { random_id = 1, id = 7 },
                new TL.UpdateNewChannelMessage { message = message }] };
            Check(TelegramMt.PostedIds(reply, [1], "-1000000000042", 99).Single() == 7);
            foreach (var (chat, topic, random) in new[] { ("-1000000000042", 12, 1), ("-1000000000043", 99, 1), ("-1000000000042", 99, 3) })
            {
                try { TelegramMt.PostedIds(reply, [random], chat, topic); throw new Exception("Wrong confirmation accepted"); }
                catch (InvalidDataException) { }
            }
            Check(TelegramMt.ChannelId("-1000000000042") == 42 && TelegramMt.ChannelId("-42") == 0);
            Check(TelegramMt.Counters(message, 42, 7) == new MetricValues(29, null, 3));
            Check(TelegramMt.Counters(message, 42, 8) == null && TelegramMt.Counters(message, 41, 7) == null);
            Check(TelegramMt.DiscussionCopy([message], 88, 12, 42) == 7 && TelegramMt.DiscussionCopy([message], 88, 13, 42) == null);
            Check(TelegramMt.SentIds(new TL.UpdateShortSentMessage { id = 8 }, [123]).Single() == 8);
            Check(TelegramMt.SentIds(new TL.Updates { updates = [new TL.UpdateMessageID { random_id = 2, id = 7 },
                new TL.UpdateMessageID { random_id = 1, id = 6 }] }, [1, 2]).SequenceEqual(new long[] { 6, 7 }));
        });

        await run("Python schedule imports once, paused, with copied media and original due date", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-paused-");
            try
            {
                var store = new Store(folder.FullName);
                await store.InitializeAsync();
                var planner = new QueuePlanner(store);
                var file = Path.Combine(folder.FullName, "photo.png");
                await File.WriteAllBytesAsync(file, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                var due = DateTimeOffset.UtcNow.AddDays(-2);
                var row = new MigrationItem("scheduled:42", "Расписание", "work", new("Title", "body", file), [], ScheduledAt: due);
                var incomplete = row with { Key = "scheduled:43", Incomplete = true };
                var archive = row with { Key = "scheduled:44", Kind = "Архив расписания" };
                var record = new MigrationRecord("archive", folder.FullName, [row, incomplete, archive], []);
                PublishTarget target = new(new(), "demo");
                var job = await planner.ImportPausedAsync(record, row, target);
                Check(job.State == QueueState.Paused && job.Due == due && !job.SendNow && job.Draft.ImagePath != file);
                foreach (var invalid in record.Items)
                {
                    try { await planner.ImportPausedAsync(record, invalid, target); throw new Exception("Unprotected import"); }
                    catch (InvalidOperationException) { }
                }
                File.Delete(file);
                Check(File.Exists(job.Draft.ImagePath) && (await store.QueueAsync()).Count == 1 && await store.ClaimDueAsync(DateTimeOffset.UtcNow) == null);
            }
            finally { folder.Delete(true); }
        });

        await run("Analytics compares weekly estimates with the median of the same channel", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var posts = new[] { 1, 8, 10, 12, 14 }.Select((age, i) => new LibraryPost(Guid.NewGuid(), Guid.NewGuid(),
                "telegram", i == 4 ? "other" : "channel", ["7"], now.AddDays(-age), "", "", DeliveryState.Sent)).ToArray();
            int[] scores = [68, 80, 100, 120, 500];
            var metrics = posts.Select((p, i) => new MetricSample(Guid.NewGuid(), p.Id, now, new(scores[i]), "test")).ToArray();
            var rows = PublicationAnalytics.Build(new(posts, metrics, new HashSet<Guid>()), now);
            var recent = rows.Single(r => r.Post == posts[0]);
            Check(recent.ByViews && recent.Baseline == 100 && recent.Estimate is > 99.9 and < 100.1 && recent.Index is > .999 and < 1.001);
            Check(rows.Single(r => r.Post == posts[4]).Index == null);
            return Task.CompletedTask;
        });

        await run("Album hashtag suggestions prioritize selected species and respect the rating", () =>
        {
            var draft = new Draft(ImagePath: "a.png", AdditionalImagePaths: ["b.png"], BooruImageTags: ["dragon", "wolf"],
                HashtagSettings: new(Safe: "SFW", Erotic: "mature", Constant: "wolf art"));
            var tags = HashtagSuggestions.Build(draft, new() { ["fox"] = .85f, ["cat"] = .42f }, new());
            if (tags != "#sfw #dragon #wolf #fox #art") throw new Exception(tags);
            return Task.CompletedTask;
        });

        await run("DeviantArt changed access cannot fall back to a public post", () =>
        {
            var access = DeviantArtAccess.Create(Guid.NewGuid().ToString("N"), "artist", "3,5", "A\nA\nB");
            Check(access.Price == "3.50" && access.Tiers == "A\nB");
            var options = new AppOptions(Platform: "deviantart", DestinationId: "id", DeviantArtAccess: access);
            var job = new ScheduledPost(Guid.NewGuid(), default, default, new(), options, "demo");
            foreach (var changed in new DeviantArtAccess?[] { null, access with { Price = "4.00" }, access with { Tiers = "B" } })
            {
                try
                {
                    DestinationRouting.RequireForJob(job, [new("id", "test", options with { DeviantArtAccess = changed }, "demo")]);
                    throw new Exception("Changed access accepted");
                }
                catch (QueuePausedException) { }
            }
            return Task.CompletedTask;
        });
    }
}
