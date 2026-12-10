using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace CrossPost.Core;

public sealed record DeviantArtSession(string ClientId, string ClientSecret, string AccessToken,
    string RefreshToken, DateTimeOffset ExpiresAt, string UserId, string Username)
{
    public override string ToString() => "DeviantArt account " + UserId;
}

public sealed class DeviantArtLogin
{
    public const string Redirect = "http://localhost:8765/callback";
    private readonly string _clientId;
    private readonly string _verifier = RandomText(48);
    private readonly string _state = RandomText(24);
    private readonly DateTimeOffset _expires = DateTimeOffset.UtcNow.AddMinutes(5);

    public DeviantArtLogin(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !clientId.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Укажите числовой Client ID приложения DeviantArt.");
        _clientId = clientId;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string RandomText(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public Uri AuthorizationUrl => new("https://www.deviantart.com/oauth2/authorize?" + string.Join("&", new KeyValuePair<string, string>[]
    {
        new("response_type", "code"), new("client_id", _clientId), new("redirect_uri", Redirect),
        new("scope", "basic user browse stash publish"), new("state", _state),
        new("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)))), new("code_challenge_method", "S256")
    }.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))));

    public async Task<DeviantArtSession> CompleteAsync(HttpClient http, string clientId, string clientSecret,
        string callback, CancellationToken ct)
    {
        if (clientId != _clientId || string.IsNullOrWhiteSpace(clientSecret) || DateTimeOffset.UtcNow >= _expires ||
            !Uri.TryCreate(callback.Trim(), UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Path) != Redirect ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Начните новый вход DeviantArt и вставьте полный адрес возврата.");
        var values = HttpUtility.ParseQueryString(uri.Query);
        if (values.GetValues("state") is not [var state] || state != _state)
            throw new InvalidOperationException("Адрес возврата относится к другой попытке входа в DeviantArt.");
        if (values["error"] is not null || values.GetValues("code") is not [var code] || string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("DeviantArt не выдал код входа. Начните вход заново.");

        var session = await DeviantArtApi.ExchangeAsync(http, new(_clientId, clientSecret, "", "", default, "", ""),
            [new("grant_type", "authorization_code"), new("code", code), new("redirect_uri", Redirect), new("code_verifier", _verifier)], ct);
        var (id, name) = await DeviantArtApi.IdentityAsync(http, session.AccessToken, ct);
        return session with { UserId = id, Username = name };
    }
}

internal static class DeviantArtApi
{
    internal const string Api = "https://www.deviantart.com/api/v1/oauth2/";
    internal sealed class Failure(string message, bool unknown) : InvalidOperationException(message)
    {
        public bool Unknown { get; } = unknown;
    }

    internal static async Task<DeviantArtSession> RefreshAsync(HttpClient http, DeviantArtSession session, CancellationToken ct)
    {
        if (session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return session;
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
            throw new InvalidOperationException("Вход DeviantArt истёк. Подключите аккаунт заново.");
        return await ExchangeAsync(http, session,
            [new("grant_type", "refresh_token"), new("refresh_token", session.RefreshToken)], ct);
    }

    internal static async Task<DeviantArtSession> ExchangeAsync(HttpClient http, DeviantArtSession session,
        KeyValuePair<string, string>[] fields, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent(fields.Append(new("client_id", session.ClientId)).Append(new("client_secret", session.ClientSecret)));
        var result = await RequestAsync(http, HttpMethod.Post, "https://www.deviantart.com/oauth2/token", body, null, "вход", false, ct);
        var access = String(result, "access_token");
        if (string.IsNullOrWhiteSpace(access) || access.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("DeviantArt не выдал ключ доступа.");
        var refresh = String(result, "refresh_token");
        var seconds = result.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number &&
            expires.TryGetInt32(out var lifetime) && lifetime > 0 ? lifetime : 3600;
        return session with { AccessToken = access, RefreshToken = refresh ?? session.RefreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds) };
    }

    internal static async Task<(string Id, string Name)> IdentityAsync(HttpClient http, string token, CancellationToken ct)
    {
        var result = await RequestAsync(http, HttpMethod.Get, Api + "user/whoami", null, token, "проверка аккаунта", false, ct);
        var name = String(result, "username");
        if (!Guid.TryParse(String(result, "userid"), out var id) || string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("DeviantArt не подтвердил идентификатор аккаунта.");
        return (id.ToString("D"), name);
    }

    internal static string? String(JsonElement result, string name) => result.ValueKind == JsonValueKind.Object &&
        result.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    internal static async Task<JsonElement> RequestAsync(HttpClient http, HttpMethod method, string url, HttpContent? body,
        string? token, string step, bool mutation, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url) { Content = body };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new Failure($"DeviantArt: {step}, HTTP {(int)response.StatusCode}.",
                    mutation && response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests));
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (String(root, "status") == "error" || String(root, "error") is not null)
            {
                var error = String(root, "error");
                var knownRefusal = error is "invalid_token" or "insufficient_scope" or "invalid_request" or "invalid_grant";
                throw new Failure($"DeviantArt: не удалось выполнить действие «{step}».",
                    mutation && !knownRefusal);
            }
            return root.Clone();
        }
        catch (OperationCanceledException) when (!mutation && ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or JsonException)
        { throw new Failure($"DeviantArt: не получено подтверждение действия «{step}».", mutation); }
    }
}
