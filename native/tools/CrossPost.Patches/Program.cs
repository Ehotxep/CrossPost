using CrossPost.Update;
using System.Text.Json;

if (args is ["--bases", var version, var feed])
{
    // Only releases starting with 0.1.0-dev understand this format.
    var next = NativeVersion.Parse(version);
    var first = NativeVersion.Parse("0.1.0-dev");
    using var releases = JsonDocument.Parse(File.ReadAllText(feed));
    var bases = releases.RootElement.EnumerateArray()
        .Select(r => UpdateFeed.Select("[" + r.GetRawText() + "]", "0.0.0", true))
        .OfType<NativeRelease>()
        .Where(r => r.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
        .Select(r => (r.Version, Number: NativeVersion.Parse(r.Version)))
        .Where(r => r.Number.Major == next.Major && r.Number.CompareTo(first) >= 0 && r.Number.CompareTo(next) < 0)
        .OrderByDescending(r => r.Number).Take(3);
    foreach (var item in bases) Console.WriteLine(item.Version);
    return;
}


if (args is not [var from, var source, var to, var target, var folder])
    throw new ArgumentException("Usage: CrossPost.Patches FROM OLD.zip TO NEW.zip OUTPUT_DIRECTORY");
var kind = NativeVersion.Parse(from).UpgradeTo(NativeVersion.Parse(to));
if (kind == UpdateKind.Major) return;
var temp = Directory.CreateTempSubdirectory("crosspost-patch-");
try
{
    var before = await UpdatePackage.VerifyAsync(source, File.ReadAllText(source + ".sha256").Trim(), from, temp.FullName);
    var after = await UpdatePackage.VerifyAsync(target, File.ReadAllText(target + ".sha256").Trim(), to);
    var patch = Path.Combine(temp.FullName, PatchManifest.Archive(from, to));
    await PatchBuilder.CreateAsync(temp.FullName, before, target, after, patch);
    if (new FileInfo(patch).Length >= new FileInfo(target).Length) return;
    var sum = await UpdatePackage.HashAsync(patch);
    var restored = await UpdatePackage.VerifyPatchAsync(patch, sum, to, from, temp.FullName, Path.Combine(temp.FullName, "restored"));
    if (!restored.Files.SequenceEqual(after.Files)) throw new InvalidDataException("Patch does not match the full release.");
    Directory.CreateDirectory(folder);
    var output = Path.Combine(folder, Path.GetFileName(patch));
    File.Copy(patch, output);
    File.WriteAllText(output + ".sha256", sum);
    Console.WriteLine($"{kind} {from} -> {to}: {new FileInfo(output).Length} bytes, {restored.Files.Length} files verified");
}
finally { temp.Delete(true); }
