using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CrossPost.Update;

internal static class PatchChecks
{
    private const string From = "0.1.0-dev", To = "0.1.1-dev";
    private const string Exe = "CrossPost.Native.exe";
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static object Release(string version, long size = 10000, long patchSize = 100, string from = From, string host = "github.com")
    {
        var tag = "native-v" + version;
        var full = $"CrossPost-Native-Prototype-{version}-win-x64.zip";
        var patch = PatchManifest.Archive(from, version);
        var assets = new[] { full, full + ".sha256", patch, patch + ".sha256" }.Select(name => new
        {
            name, size = name == full ? size : patchSize, digest = "sha256:" + new string('a', 64),
            browser_download_url = $"https://{(name == patch ? host : "github.com")}/Ehotxep/CrossPost/releases/download/{tag}/{name}"
        });
        return new { tag_name = tag, assets, draft = false, prerelease = version.Contains('-') };
    }

    private static async Task<PackageManifest> MakeAsync(string archive, string version, Dictionary<string, byte[]> contents)
    {
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        foreach (var item in contents)
        {
            using var output = zip.CreateEntry(item.Key).Open();
            await output.WriteAsync(item.Value);
        }
        var manifest = new PackageManifest("CrossPost.Native", version, "win-x64", contents.Select(item =>
            new PackageFile(item.Key, item.Value.Length, Convert.ToHexString(SHA256.HashData(item.Value)))).ToArray());
        using var entry = zip.CreateEntry(UpdatePackage.ManifestName).Open();
        await JsonSerializer.SerializeAsync(entry, manifest);
        return manifest;
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply(byte[] bytes)
        => (_, _) => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("update scope selects the newest allowed release and never patches major upgrades", () =>
        {
            var feed = JsonSerializer.Serialize(new[] { Release(To), Release("0.2.0-dev.1"), Release("1.0.0") });
            Check(UpdateFeed.Select(feed, From, true) is { Kind: UpdateKind.Major, Patch: null }, "major");
            Check(UpdateFeed.Select(feed, From, true, UpdateKind.Minor) is { Kind: UpdateKind.Minor, Patch.From: From }, "minor");
            Check(UpdateFeed.Select(feed, From, true, UpdateKind.Patch) is { Kind: UpdateKind.Patch, Version: To, Patch.From: From }, "fix");
            Check(UpdateFeed.Select(feed, From, false, UpdateKind.Minor) is null, "preview leak");
            foreach (var item in new[] { Release(To, from: "0.0.26-dev"), Release(To, patchSize: 10000), Release(To, host: "evil.test") })
                Check(UpdateFeed.Select(JsonSerializer.Serialize(new[] { item }), From, true) is { Patch: null }, "unsafe patch");
            return Task.CompletedTask;
        });

        var root = Directory.CreateTempSubdirectory();
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var data = Directory.CreateDirectory(Path.Combine(root.FullName, "data")).FullName;
            var old = Path.Combine(root.FullName, "old.zip");
            var full = Path.Combine(root.FullName, "full.zip");
            var delta = Path.Combine(root.FullName, "patch.zip");
            var bytes = new byte[PatchManifest.BlockSize * 5];
            new Random(12).NextBytes(bytes);
            var contents = new Dictionary<string, byte[]> { [Exe] = [1], [PatchManifest.Updater] = bytes, ["lib/core.dll"] = [2], ["obsolete"] = [3] };
            var before = await MakeAsync(old, From, contents);
            await UpdatePackage.VerifyAsync(old, await UpdatePackage.HashAsync(old), From, install);
            contents.Remove("obsolete");
            contents["added"] = [4];
            contents[Exe] = [5];
            contents[PatchManifest.Updater] = [1, 2, 3, .. bytes];
            var after = await MakeAsync(full, To, contents);
            await PatchBuilder.CreateAsync(install, before, full, after, delta);
            var sum = await UpdatePackage.HashAsync(delta);
            var fullSum = await UpdatePackage.HashAsync(full);
            var patchBytes = await File.ReadAllBytesAsync(delta);
            var fullBytes = await File.ReadAllBytesAsync(full);
            var release = UpdateFeed.Select(JsonSerializer.Serialize(new[] { Release(To, fullBytes.Length, patchBytes.Length) }), From, true)!;
            release = release with { Digest = fullSum, Patch = release.Patch! with { Digest = sum } };
            var patchChecksum = Reply(System.Text.Encoding.UTF8.GetBytes(sum));
            var fullChecksum = Reply(System.Text.Encoding.UTF8.GetBytes(fullSum));

            await run("pinned ECDSA key accepts a signed patch and refuses a substituted signature", async () =>
            {
                using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var key = signer.ExportSubjectPublicKeyInfoPem();
                var signature = signer.SignData(patchBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                using var http = new HttpClient(new ScriptedHandler(patchChecksum, Reply(signature), Reply(patchBytes)));
                var result = await new UpdateFeed(http, key).DownloadBestAsync(release, install, Path.Combine(data, "signed"), null, null, default);
                Check(result.Sha256 == sum, "signed patch");
                var handler = new ScriptedHandler(fullChecksum, Reply(signature));
                using var bad = new HttpClient(handler);
                try { await new UpdateFeed(bad, key).DownloadBestAsync(release with { Patch = null }, install, Path.Combine(data, "forged"), null, null, default); }
                catch (CryptographicException) { return; }
                throw new Exception("wrong signature accepted");
            });
            await run("verified patch downloads without the full archive and cancellation never starts fallback", async () =>
            {
                Check(patchBytes.Length < fullBytes.Length / 2, "shifted blocks not reused");
                using var http = new HttpClient(new ScriptedHandler(patchChecksum, Reply(patchBytes)));
                var result = await new UpdateFeed(http).DownloadBestAsync(release, install, Path.Combine(data, "fast"), null, null, default);
                Check(result.PatchFrom == From && result.Sha256 == sum, "full download");
                using var cancel = new CancellationTokenSource();
                using var stopped = new HttpClient(new ScriptedHandler((_, _) => { cancel.Cancel(); throw new OperationCanceledException(); }));
                try { await new UpdateFeed(stopped).DownloadBestAsync(release, install, Path.Combine(data, "cancel"), null, () => throw new Exception("cancel ignored"), cancel.Token); }
                catch (OperationCanceledException) { return; }
                throw new Exception("cancellation lost");
            });
            await run("modified installation and corrupted patch fall back to verified full ZIP", async () =>
            {
                var local = Path.Combine(install, "lib/core.dll");
                foreach (var modified in new[] { true, false })
                {
                    var download = (byte[])patchBytes.Clone();
                    if (modified) await File.WriteAllBytesAsync(local, [7]); else download[0]++;
                    var handler = new ScriptedHandler(patchChecksum, Reply(download), fullChecksum, Reply(fullBytes));
                    using var http = new HttpClient(handler);
                    var fallback = false;
                    var result = await new UpdateFeed(http).DownloadBestAsync(release, install, Path.Combine(data, "slow" + modified),
                        null, () => fallback = true, default);
                    Check(fallback && handler.Calls == 4 && result.PatchFrom is null && result.Sha256 == fullSum, "unsafe fallback");
                    await File.WriteAllBytesAsync(local, [2]);
                }
            });
            await run("patch refuses wrong version, out-of-range blocks and missing data", async () =>
            {
                foreach (var offsets in new int[]?[] { null, [int.MaxValue,0,0,0,0,0], [-1,-1,-1,-1,-1,-1] })
                {
                    var broken = Path.Combine(data, Guid.NewGuid() + ".zip");
                    File.Copy(delta, broken);
                    using (var zip = ZipFile.Open(broken, ZipArchiveMode.Update))
                    {
                        zip.GetEntry(PatchManifest.Name)!.Delete();
                        using var entry = zip.CreateEntry(PatchManifest.Name).Open();
                        await JsonSerializer.SerializeAsync(entry, new PatchManifest(1, offsets is null ? "0.0.9" : From, offsets));
                    }
                    try { await UpdatePackage.VerifyPatchAsync(broken, await UpdatePackage.HashAsync(broken), To, From, install); }
                    catch (Exception e) when (e is InvalidOperationException or EndOfStreamException) { continue; }
                    throw new Exception("malformed patch accepted");
                }
            });
            await run("patch transaction rolls back database and files then installs additions, updates and removals", async () =>
            {
                var database = Path.Combine(data, "prototype.db");
                await File.WriteAllTextAsync(database, "before");
                foreach (var accept in new[] { false, true })
                {
                    var request = new UpdateRequest(install, data, delta, sum, To, 1, 0, false, Guid.NewGuid().ToString("N"), From);
                    var tx = Directory.CreateDirectory(Path.Combine(data, request.Token)).FullName;
                    var launched = false;
                    try
                    {
                        await UpdateTransaction.ApplyAsync(request, tx, () => Task.CompletedTask, async _ =>
                        {
                            foreach (var item in contents)
                                Check((await File.ReadAllBytesAsync(Path.Combine(install, item.Key))).SequenceEqual(item.Value), item.Key);
                            Check(!File.Exists(Path.Combine(install, "obsolete")), "obsolete file left behind");
                            if (!accept) await File.WriteAllTextAsync(database, "after");
                            launched = true;
                            return accept;
                        });
                    }
                    catch (InvalidOperationException) when (!accept && launched) { }
                    Check(launched && File.Exists(Path.Combine(install, "obsolete")) != accept &&
                        File.ReadAllBytes(Path.Combine(install, Exe))[0] == (accept ? 5 : 1) && File.ReadAllText(database) == "before", "rollback");
                }
            });
        }
        finally { root.Delete(true); }
    }
}
