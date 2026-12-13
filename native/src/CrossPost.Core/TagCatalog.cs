using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace CrossPost.Core;

public record CatalogState(DateTimeOffset? Checked = null, DateTimeOffset? Updated = null,
    Dictionary<string, string>? Versions = null)
{
    public bool Due(int days, DateTimeOffset now) => days > 0 && (Checked == null || now >= Checked.Value.AddDays(days));
}

public record CatalogTag(string Name, int Category, string[] Implied);

/// <summary>Site-specific public exports. Only a fully imported snapshot replaces the live file.</summary>
public sealed class TagCatalog(string directory, string platform)
{
    private static readonly string[] Kinds = ["tags", "tag_aliases", "tag_implications"];
    private readonly string _file = Path.Combine(directory, BooruClient.HostFor(platform) + ".sqlite");
    private readonly Uri _base = new("https://" + BooruClient.HostFor(platform) + "/");
    public long Bytes => File.Exists(_file) ? new FileInfo(_file).Length : 0;
    private SqliteConnection Open(string? staging = null)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = staging ?? _file, Pooling = false,
            Mode = staging == null ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        db.Open();
        return db;
    }

    public CatalogState State()
    {
        if (!File.Exists(_file)) return new();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data FROM meta";
        return JsonSerializer.Deserialize<CatalogState>((string)cmd.ExecuteScalar()!)!;
    }

    public Dictionary<string, CatalogTag> Lookup(IEnumerable<string> names)
    {
        var result = new Dictionary<string, CatalogTag>();
        if (!File.Exists(_file)) return result;
        using var db = Open();
        using var cmd = db.CreateCommand();
        var p = cmd.Parameters.Add("$name", SqliteType.Text);
        foreach (var raw in names.Distinct())
        {
            var name = raw;
            var seen = new HashSet<string>();
            cmd.CommandText = "SELECT target FROM tag_aliases WHERE name=$name";
            while (seen.Add(name) && seen.Count < 16)
            {
                p.Value = name;
                if (cmd.ExecuteScalar() is not string alias) break;
                name = alias;
            }
            p.Value = name;
            cmd.CommandText = "SELECT category FROM tags WHERE name=$name";
            var category = Convert.ToInt32(cmd.ExecuteScalar() ?? -1);
            cmd.CommandText = "SELECT target FROM tag_implications WHERE name=$name LIMIT 64";
            using var reader = cmd.ExecuteReader();
            var implied = new List<string>();
            while (reader.Read()) implied.Add(reader.GetString(0));
            result[raw] = new(name, category, implied.ToArray());
        }
        return result;
    }

    public string[] Search(string prefix)
    {
        if (prefix.Length < 2 || !File.Exists(_file)) return [];
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT name FROM tags WHERE name >= $key AND name < $end
            UNION SELECT name FROM tag_aliases WHERE name >= $key AND name < $end
            ORDER BY name LIMIT 10
            """;
        cmd.Parameters.AddWithValue("$key", prefix);
        cmd.Parameters.AddWithValue("$end", prefix + "\uffff");
        using var reader = cmd.ExecuteReader();
        var matches = new List<string>();
        while (reader.Read()) matches.Add(reader.GetString(0));
        return matches.ToArray();
    }

    private record Export(Uri Address, string Version);

    private async Task<Dictionary<string, Export>> Discover(HttpClient client, CancellationToken ct)
    {
        var items = new Dictionary<string, Export>();
        using var response = await client.GetAsync(new Uri(_base, "db_exports.json"), ct);
        if (response.IsSuccessStatusCode)
        {
            try
            {
                using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (data.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var item in data.RootElement.EnumerateArray())
                    {
                        if (!item.TryGetProperty("name", out var key) || !Kinds.Contains(key.ToString()) ||
                            !item.TryGetProperty("url", out var url)) continue;
                        var address = new Uri(_base, url.ToString());
                        var version = item.TryGetProperty("updated_at", out var stamp) ? stamp.ToString() : "";
                        items[key.ToString()] = new(address, address.AbsolutePath + "|" + version);
                    }
            }
            catch (JsonException) { /* Older instances expose an HTML directory instead. */ }
        }
        if (items.Count != Kinds.Length)
        {
            var listing = await client.GetStringAsync(new Uri(_base, "db_export/"), ct);
            foreach (var kind in Kinds)
            {
                var file = Regex.Matches(listing, @"\b" + kind + @"-\d{4}-\d\d-\d\d\.csv\.gz")
                    .Select(m => m.Value).OrderDescending(StringComparer.Ordinal).FirstOrDefault()
                    ?? throw new InvalidDataException("Нет полной выгрузки тегов для " + _base.Host);
                items[kind] = new(new Uri(_base, "db_export/" + file), file);
            }
        }
        foreach (var item in items.Values)
            if (item.Address.Scheme != "https" || !item.Address.IsDefaultPort || item.Address.UserInfo.Length > 0 ||
                !(item.Address.Host == _base.Host || item.Address.Host.EndsWith("." + _base.Host, StringComparison.Ordinal)))
                throw new InvalidDataException("Неизвестный источник словаря.");
        return items;
    }

    public async Task<bool> RefreshAsync(HttpClient client, DateTimeOffset now, CancellationToken ct)
    {
        var exports = await Discover(client, ct);
        var old = State();
        var changes = Kinds.Where(k => old.Versions?.GetValueOrDefault(k) != exports[k].Version).ToArray();
        Directory.CreateDirectory(directory);
        var staging = _file + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (changes.Length > 0 && changes.Length < Kinds.Length) File.Copy(_file, staging);
            using (var db = Open(changes.Length > 0 ? staging : _file))
            {
                foreach (var kind in changes)
                {
                    using var response = await client.GetAsync(exports[kind].Address, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    using var file = await response.Content.ReadAsStreamAsync(ct);
                    using var cancel = ct.Register(file.Dispose);
                    await Task.Run(() => Import(db, kind, file, ct), ct);
                }
            }
            var state = new CatalogState(now, changes.Length > 0 ? now : old.Updated,
                exports.ToDictionary(e => e.Key, e => e.Value.Version));
            ct.ThrowIfCancellationRequested();
            using (var db = Open(changes.Length > 0 ? staging : _file))
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE IF NOT EXISTS meta(data TEXT); DELETE FROM meta; INSERT INTO meta VALUES($data)";
                cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(state));
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
                tx.Commit();
            }
            if (changes.Length > 0) File.Move(staging, _file, true);
            return changes.Length > 0;
        }
        finally { File.Delete(staging); }
    }

    private static void Import(SqliteConnection db, string kind, Stream file, CancellationToken ct)
    {
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var csv = new TextFieldParser(gzip);
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? throw new InvalidDataException("Пустая выгрузка.");
        var tags = kind == "tags";
        var a = Array.IndexOf(header, tags ? "name" : "antecedent_name");
        var b = Array.IndexOf(header, tags ? "category" : "consequent_name");
        var status = Array.IndexOf(header, "status");
        if (a < 0 || b < 0) throw new InvalidDataException("Неизвестный формат " + kind);
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var columns = tags ? "name TEXT PRIMARY KEY,category INTEGER" : "name TEXT,target TEXT,PRIMARY KEY(name,target)";
        command.CommandText = $"DROP TABLE IF EXISTS {kind}; CREATE TABLE {kind}({columns}) WITHOUT ROWID";
        command.ExecuteNonQuery();
        command.CommandText = $"INSERT OR REPLACE INTO {kind} VALUES ($a,$b)";
        var key = command.Parameters.Add("$a", SqliteType.Text);
        var value = command.Parameters.Add("$b", tags ? SqliteType.Integer : SqliteType.Text);
        command.Prepare();
        var count = 0;
        while (csv.ReadFields() is { } fields)
        {
            ct.ThrowIfCancellationRequested();
            if (fields.Length != header.Length) throw new InvalidDataException("Повреждённая строка " + kind);
            if (!tags && status >= 0 && fields[status] != "active") continue;
            key.Value = fields[a];
            value.Value = tags ? int.Parse(fields[b], System.Globalization.CultureInfo.InvariantCulture) : fields[b];
            command.ExecuteNonQuery();
            if (++count > 10000000) throw new InvalidDataException("Слишком большая выгрузка.");
        }
        if (count == 0) throw new InvalidDataException("Пустой словарь " + kind);
        tx.Commit();
    }
}
