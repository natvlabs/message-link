using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

public enum SearchKind { Conversations, Participants, Messages }
public enum SearchContent { All, Photos, Videos, Links, Files, Audio, Calls, Voicemail }
// From and Through are the days a person picked, both included. FromTime and BeforeTime are the same days as moments (the
// first one in, and the first one after), which decide where they are given: the days alone would be read by the clock of
// whichever computer searches (MessageSearch).
public sealed record SearchFilters(string? Person = null, string? Service = null, DateOnly? From = null,
    DateOnly? Through = null, SearchContent Content = SearchContent.All, IReadOnlyList<string>? LinkedChatIds = null,
    DateTimeOffset? FromTime = null, DateTimeOffset? BeforeTime = null)
{
    public bool IsActive => !string.IsNullOrWhiteSpace(Person) || !string.IsNullOrWhiteSpace(Service) ||
        From is not null || Through is not null || FromTime is not null || BeforeTime is not null || Content != SearchContent.All;
}
public sealed record SearchRequest(string Query, SearchKind Kind, string? ChatId = null, SearchFilters? Filters = null)
{
    public bool CanSearch => Query.Length <= 1000 && (!string.IsNullOrWhiteSpace(Query) ||
        Kind == SearchKind.Messages && (ChatId is not null || Filters?.IsActive == true));
}
public sealed record SearchHit(ChatSummary Chat, ChatMessage? Message);

public interface ISearchScopeInfo
{
    string SearchScopeDescription { get; }
}

public interface ISearchBackend
{
    Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default);
}
