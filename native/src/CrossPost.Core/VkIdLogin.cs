using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace CrossPost.Core;

public sealed record VkIdSession(string AppId, string UserId, string DeviceId, string AccessToken,
    string RefreshToken, DateTimeOffset ExpiresAt, string Redirect = "https://localhost/callback")
{
    public override string ToString() => "VK ID account " + UserId;

    public Task<VkIdSession> RefreshAsync(HttpClient http, CancellationToken ct)
    {
        if (ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return Task.FromResult(this);
        if (string.IsNullOrWhiteSpace(RefreshToken)) throw new InvalidOperationException("Вход VK ID истёк. Подключите аккаунт заново.");
        return ExchangeAsync(http, this, [new("grant_type", "refresh_token"), new("refresh_token", RefreshToken),
            new("state", VkIdLogin.RandomText(24))], ct);
    }

    internal static async Task<VkIdSession> ExchangeAsync(HttpClient http, VkIdSession session,
        KeyValuePair<string, string>[] fields, CancellationToken ct)
    {
        try
        {
            using var body = new FormUrlEncodedContent(fields.Append(new("client_id", session.AppId))
                .Append(new("device_id", session.DeviceId)));
            using var response = await http.PostAsync("https://id.vk.com/oauth2/auth", body, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"VK ID отклонил запрос (HTTP {(int)response.StatusCode}). Проверьте подключение.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var access = Field(root, "access_token");
            if (string.IsNullOrWhiteSpace(access) || access.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("VK ID не выдал токен доступа. Проверьте подключение или войдите заново.");
            var user = Field(root, "user_id");
            if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(session.UserId) && user != session.UserId)
                throw new InvalidOperationException("VK ID вернул токен другого аккаунта.");
            var expiry = Field(root, "expires_in");
            var seconds = int.TryParse(expiry, NumberStyles.None, CultureInfo.InvariantCulture, out var lifetime) && lifetime > 0
                ? lifetime : 3600;
            return session with { AccessToken = access, UserId = user ?? session.UserId,
                RefreshToken = Field(root, "refresh_token") ?? session.RefreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds) };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new InvalidOperationException("VK ID не подтвердил обновление подключения."); }
    }

    internal static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;
}

public sealed class VkIdLogin
{
    private readonly string _appId;
    private readonly Uri _redirect;
    private readonly string _verifier = RandomText(48);
    private readonly string _state = RandomText(24);
    private readonly DateTimeOffset _expires = DateTimeOffset.UtcNow.AddMinutes(5);

    public VkIdLogin(string appId, string redirect)
    {
        if (!long.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new InvalidOperationException("Укажите числовой ID приложения VK ID.");
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var callback) || callback.Scheme is not ("http" or "https") ||
            callback.Host is not ("localhost" or "127.0.0.1" or "[::1]") || callback.UserInfo.Length != 0 ||
            callback.Query.Length != 0 || callback.Fragment.Length != 0)
            throw new InvalidOperationException("Укажите зарегистрированный локальный адрес возврата VK ID, например https://localhost/callback.");
        _appId = appId;
        _redirect = callback;
    }

    internal static string RandomText(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public Uri AuthorizationUrl => new("https://id.vk.com/authorize?" + string.Join("&", new KeyValuePair<string, string>[]
    {
        new("response_type", "code"), new("client_id", _appId), new("redirect_uri", _redirect.AbsoluteUri),
        new("scope", "wall photos groups video"), new("state", _state),
        new("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)))), new("code_challenge_method", "S256")
    }.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))));

    public async Task<VkIdSession> CompleteAsync(HttpClient http, string appId, string redirect, string callback, CancellationToken ct)
    {
        if (appId != _appId || !Uri.TryCreate(redirect, UriKind.Absolute, out var configured) || configured != _redirect ||
            DateTimeOffset.UtcNow >= _expires ||
            !Uri.TryCreate(callback.Trim(), UriKind.Absolute, out var result) || result.GetLeftPart(UriPartial.Path) != _redirect.AbsoluteUri ||
            result.UserInfo.Length != 0 || result.Fragment.Length != 0)
            throw new InvalidOperationException("Начните новый вход VK ID и вставьте полный адрес возврата.");

        var values = HttpUtility.ParseQueryString(result.Query);
        JsonElement payload = default;
        if (values.GetValues("payload") is { } payloadValues)
        {
            if (payloadValues.Length != 1) throw new InvalidOperationException("VK ID вернул неоднозначный ответ.");
            try
            {
                using var document = JsonDocument.Parse(payloadValues[0]);
                payload = document.RootElement.Clone();
            }
            catch (JsonException) { throw new InvalidOperationException("Не удалось прочитать адрес возврата VK ID."); }
        }
        string? Read(string name)
        {
            var query = values.GetValues(name);
            var nested = VkIdSession.Field(payload, name);
            if (query is { Length: not 1 } || (query is [var value] && nested is not null && value != nested))
                throw new InvalidOperationException("VK ID вернул неоднозначный адрес возврата.");
            return query?.Single() ?? nested;
        }
        if (Read("state") != _state) throw new InvalidOperationException("Адрес возврата относится к другой попытке входа VK ID.");
        var code = Read("code");
        var device = Read("device_id");
        if (Read("error") is not null || string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(device))
            throw new InvalidOperationException("VK ID не выдал код или ID устройства. Проверьте настройки приложения VK ID.");
        return await VkIdSession.ExchangeAsync(http, new(_appId, "", device, "", "", default, _redirect.AbsoluteUri),
            [new("grant_type", "authorization_code"), new("code", code), new("redirect_uri", _redirect.AbsoluteUri),
                new("code_verifier", _verifier), new("state", _state)], ct);
    }
}
