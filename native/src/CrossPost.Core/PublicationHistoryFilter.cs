namespace CrossPost.Core;

public sealed record PublicationHistoryFilter(string Query = "", string? Platform = null, DeliveryState? State = null,
    DateOnly? From = null, DateOnly? To = null)
{
    public bool Matches(Publication publication, TimeZoneInfo timeZone)
    {
        if ((Platform is not null && publication.Platform != Platform) || (State is not null && publication.Delivery.State != State))
            return false;
        if (From.HasValue || To.HasValue)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(publication.Created, timeZone).DateTime);
            if ((From is { } from && day < from) || (To is { } to && day > to)) return false;
        }

        var query = Query.Trim();
        if (query.Length == 0) return true;
        bool Contains(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        return Contains(publication.EditText) || Contains(publication.Draft.PlainText)
            || Contains(publication.Options?.DestinationName) || Contains(publication.Options?.Chat)
            || Contains(publication.Delivery.ChatId);
    }
}
