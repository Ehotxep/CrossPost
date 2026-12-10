using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed class VkClient(HttpClient http, string token, string groupId, string? expectedAccount = null) : IPublisher
{
    private sealed class VkFailure(string message, bool unknown = false) : Exception(message)
    {
        public bool Unknown { get; } = unknown;
    }

    public static string NormalizeGroup(string value)
    {
        if (!long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var group) ||
            group is 0 or long.MinValue)
            throw new InvalidOperationException("Укажите числовой ID сообщества ВКонтакте.");
        return Math.Abs(group).ToString(CultureInfo.InvariantCulture);
    }

    public async Task<string> InspectAsync(CancellationToken ct)
    {
        if (!Regex.IsMatch(token, @"\A[A-Za-z0-9._-]{12,512}\z"))
            throw new InvalidOperationException("Укажите пользовательский токен ВКонтакте.");
        try
        {
            var users = await CallAsync("users.get", ct);
            var account = PositiveId(First(users), "id");
            if (expectedAccount is not null && expectedAccount != account)
                throw new InvalidOperationException("Токен ВКонтакте принадлежит другому аккаунту. Пост не создавался.");
            var result = await CallAsync("groups.getById", ct, fields: [("group_id", groupId), ("fields", "is_admin,admin_level")]);
            var group = First(result.ValueKind == JsonValueKind.Object && result.TryGetProperty("groups", out var groups)
                ? groups : result);
            if (PositiveId(group, "id") != groupId)
                throw new InvalidOperationException("ВКонтакте вернул сведения о другом сообществе.");
            var isAdmin = group.TryGetProperty("is_admin", out var admin) &&
                admin.ValueKind == JsonValueKind.Number && admin.TryGetInt32(out var level) && level == 1;
            if (!isAdmin && !await CanManageGroupAsync(ct))
                throw new InvalidOperationException("ВКонтакте не подтвердил права на публикацию в сообществе.");
            return account;
        }
        catch (VkFailure error) { throw new InvalidOperationException(error.Message); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or IndexOutOfRangeException or FormatException)
        { throw new InvalidOperationException("ВКонтакте вернул неполные сведения об аккаунте или сообществе."); }
    }

    private async Task<bool> CanManageGroupAsync(CancellationToken ct)
    {
        const int pageSize = 1000;
        var offset = 0;
        while (true)
        {
            var response = await CallAsync("groups.get", ct, fields: [("filter", "admin,editor"),
                ("count", pageSize.ToString(CultureInfo.InvariantCulture)), ("offset", offset.ToString(CultureInfo.InvariantCulture))]);
            if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return false;
            if (items.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Number && item.ToString() == groupId))
                return true;
            if (items.GetArrayLength() != pageSize || offset > int.MaxValue - pageSize) return false;
            offset += pageSize;
        }
    }

    public async Task<string> CheckAsync(CancellationToken ct) => "Аккаунт ВКонтакте: " + await InspectAsync(ct);

    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        if (chat != groupId || NormalizeGroup(groupId) != groupId)
            throw new InvalidOperationException("Сообщество ВКонтакте не совпадает с сохранённым назначением.");
        draft = draft.ForPlatform("vk");
        draft.Validate("vk");
        var pending = new Delivery(DeliveryState.Sending, chat, Kind: "vk");
        var attachments = new List<string>();
        try
        {
            await InspectAsync(ct);
            foreach (var path in draft.Images)
                attachments.Add(Draft.IsMp4(path) ? await UploadVideoAsync(path, draft.Title, ct) : await UploadPhotoAsync(path, ct));
        }
        catch (Exception error) when (error is VkFailure or InvalidOperationException)
        { return pending with { State = DeliveryState.Refused, Error = error.Message }; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        { return pending with { State = DeliveryState.Refused, Error = "Не удалось подготовить вложение ВКонтакте. Пост не создавался." }; }

        if (ct.IsCancellationRequested)
            return pending with { State = DeliveryState.Refused, Error = "Публикация ВКонтакте отменена до отправки." };
        if (checkpoint is not null) await checkpoint(pending);
        Delivery delivery;
        try
        {
            var result = await CallAsync("wall.post", ct, true, [("owner_id", "-" + groupId), ("from_group", "1"),
                ("message", draft.PlainText), ("attachments", string.Join(",", attachments))]);
            var post = "wall-" + groupId + "_" + PositiveId(result, "post_id");
            delivery = pending with { State = DeliveryState.Sent, RemoteMessageId = post, Link = "https://vk.com/" + post, AttachmentIds = attachments.ToArray() };
        }
        catch (VkFailure error)
        { return pending with { State = error.Unknown ? DeliveryState.Unknown : DeliveryState.Refused, Error = error.Message }; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return pending with { State = DeliveryState.Unknown, Error = "ВКонтакте не подтвердил создание записи. Проверьте стену сообщества." }; }
        if (checkpoint is not null) await checkpoint(delivery);
        return delivery;
    }

    private async Task<string> UploadVideoAsync(string path, string title, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title.Trim();
        var server = await CallAsync("video.save", ct, fields: [("group_id", groupId), ("name", name[..Math.Min(name.Length, 128)]), ("wallpost", "0"), ("is_private", "0")]);
        if (!Uri.TryCreate(server.GetProperty("upload_url").GetString(), UriKind.Absolute, out var url) || !IsUploadUrl(url))
            throw new VkFailure("ВКонтакте вернул неподдерживаемый адрес загрузки видео. Запись на стене не создавалась.");
        if (server.GetProperty("owner_id").GetInt64().ToString(CultureInfo.InvariantCulture) != "-" + groupId)
            throw new VkFailure("ВКонтакте вернул видео для другого сообщества.");
        var videoId = PositiveId(server, "video_id");
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(File.OpenRead(path));
        file.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        form.Add(file, "video_file", Path.GetFileName(path));
        var uploaded = await PostAsync(url, form, "загрузка видео", false, ct);
        if (uploaded.ValueKind != JsonValueKind.Object || uploaded.TryGetProperty("error", out _) || PositiveId(uploaded, "video_id") != videoId)
            throw new VkFailure("ВКонтакте не подтвердил загрузку видео. Запись на стене не создавалась.");
        return $"video-{groupId}_{videoId}";
    }

    private async Task<string> UploadPhotoAsync(string path, CancellationToken ct)
    {
        var server = await CallAsync("photos.getWallUploadServer", ct, fields: [("group_id", groupId)]);
        if (!Uri.TryCreate(server.GetProperty("upload_url").GetString(), UriKind.Absolute, out var url) || !IsUploadUrl(url))
            throw new VkFailure("ВКонтакте вернул неподдерживаемый адрес загрузки. Пост не создавался.");
        using var form = new MultipartFormDataContent();
        using var file = new StreamContent(File.OpenRead(path));
        file.Headers.ContentType = new MediaTypeHeaderValue(Draft.IsPng(path) ? "image/png" : "image/jpeg");
        form.Add(file, "photo", Path.GetFileName(path));
        var uploaded = await PostAsync(url, form, "загрузка фото", false, ct);
        var photo = uploaded.GetProperty("photo").GetString();
        var hash = uploaded.GetProperty("hash").GetString();
        if (string.IsNullOrWhiteSpace(photo) || photo == "[]" || string.IsNullOrWhiteSpace(hash))
            throw new VkFailure("ВКонтакте не принял фото. Пост не создавался.");
        var saved = await CallAsync("photos.saveWallPhoto", ct, fields: [("group_id", groupId), ("photo", photo),
            ("server", PositiveId(uploaded, "server")), ("hash", hash)]);
        var image = First(saved);
        var owner = image.GetProperty("owner_id").GetInt64();
        if (owner == 0) throw new JsonException();
        return $"photo{owner.ToString(CultureInfo.InvariantCulture)}_{PositiveId(image, "id")}";
    }

    private static bool IsUploadUrl(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.Port == 443 &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 &&
        new[] { ".vk.com", ".vk.ru", ".userapi.com", ".vkuserphoto.ru" }
            .Any(suffix => url.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    private static JsonElement First(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0) throw new JsonException();
        return array[0];
    }

    private static string PositiveId(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var id) || id <= 0)
            throw new JsonException();
        return id.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<JsonElement> CallAsync(string method, CancellationToken ct, bool mutation = false, (string Key, string Value)[]? fields = null)
    {
        using var body = new FormUrlEncodedContent((fields ?? []).Append((Key: "access_token", Value: token)).Append((Key: "v", Value: "5.199"))
            .Select(field => new KeyValuePair<string, string>(field.Key, field.Value)));
        var json = await PostAsync(new Uri("https://api.vk.com/method/" + method), body, method, mutation, ct);
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var error))
        {
            var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error_code", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) ? parsed : 0;
            var unknown = mutation && code is not (5 or 6 or 7 or 15 or 27 or 100 or 214);
            throw new VkFailure(unknown ? $"ВКонтакте не подтвердил создание записи (код {code}). Проверьте стену сообщества."
                : $"ВКонтакте отклонил запрос {method} (код {code}).", unknown);
        }
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("response", out var response))
            throw new VkFailure($"ВКонтакте вернул неполный ответ на {method}.", mutation);
        return response;
    }

    private async Task<JsonElement> PostAsync(Uri uri, HttpContent body, string step, bool mutation, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsync(uri, body, ct);
            if (!response.IsSuccessStatusCode) throw new VkFailure($"ВКонтакте: {step}, HTTP {(int)response.StatusCode}.", mutation);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or IOException)
        { throw new VkFailure($"ВКонтакте: {step}, подтверждение не получено." + (mutation ? " Проверьте стену сообщества." : " Пост не создавался."), mutation); }
    }

    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование записей ВКонтакте пока недоступно."));
}

public sealed class DemoVk : IPublisher
{
    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult("ДЕМО ВКонтакте");
    public Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        ct.ThrowIfCancellationRequested();
        draft.Validate("vk");
        return Task.FromResult(new Delivery(DeliveryState.Sent, chat, Kind: "vk", RemoteMessageId: "demo-" + Guid.NewGuid().ToString("N")));
    }
    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование записей ВКонтакте пока недоступно."));
}
