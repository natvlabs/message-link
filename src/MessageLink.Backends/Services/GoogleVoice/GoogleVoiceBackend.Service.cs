using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleVoice;

// Google Voice's answers to the routers (IConversationService, IMediaService). Every Voice id carries its account, and
// this one backend serves every account. Voice sends text and photos, marks read, archives, takes a conversation out of
// spam and deletes one; it cannot edit, remove, reply to or react to a message, and sends no typing. It searches only
// what this session loaded, which paging back reaches.
internal sealed partial class GoogleVoiceBackend : IConversationService, IMediaService
{
    public ServiceTag Tag => ServiceTags.GoogleVoice;
    ValueTask<ChatMessage?> IConversationService.PeekAsync(string chatId, string messageId, CancellationToken cancellationToken) => ValueTask.FromResult(PeekMessage(chatId, messageId));
    Task<bool> IConversationService.CanMarkReadAsync(string chatId, CancellationToken cancellationToken) => CanMarkReadAsync(chatId);
    Task IConversationService.MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken) => MarkReadAsync(chatId, cancellationToken);

    Task<SendPermission> IConversationService.GetSendPermissionAsync(string chatId, CancellationToken cancellationToken) => GetSendPermissionAsync(chatId);
    Task IConversationService.EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken)
        => Task.FromException(Refused($"Google Voice can't edit a sent message."));
    Task IConversationService.DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken)
        => Task.FromException(Refused($"Google Voice can't remove a sent message."));
    Task<SendReceipt> IConversationService.ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken)
        => Task.FromException<SendReceipt>(Refused($"Google Voice doesn't support replies."));
    Task IConversationService.ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken)
        => Task.FromException(Refused($"Google Voice doesn't support reactions."));
    async Task<ChatSettings> IConversationService.GetSettingsAsync(string chatId, CancellationToken cancellationToken) => new(await GetChatAsync(chatId, cancellationToken), true);
    Task<ChatSummary> IConversationService.SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken) => setting switch
    {
        ChatSetting.Archived => SetArchivedAsync(chatId, value, cancellationToken),
        ChatSetting.Spam when !value => RemoveSpamAsync(chatId, cancellationToken),
        ChatSetting.Spam => Task.FromException<ChatSummary>(Refused($"Message Link can remove a Google Voice conversation from spam, but cannot mark one as spam.")),
        _ => Task.FromException<ChatSummary>(Refused($"That setting is kept on this PC only, not on Google Voice.")),
    };

    Task<ContactOptions> IConversationService.GetContactOptionsAsync(string accountId, CancellationToken cancellationToken) => GetContactOptionsAsync(accountId);
    Task<ChatSummary> IConversationService.StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken) => StartDirectAsync(contact);
    // What New chat shows once Voice is picked. Upstream has no call for starting a group text at all.
    Task<GroupOptions> IConversationService.GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken)
        => Task.FromResult(new GroupOptions(false, $"Google Voice group texts can't be started from New chat."));
    Task<ChatSummary> IConversationService.CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken)
        => throw new SendException(false, $"Google Voice group texts can't be started from New chat.");

    Task<SendPermission> IMediaService.GetPermissionAsync(string chatId, CancellationToken cancellationToken) => GetSendPermissionAsync(chatId);
    Task<SendPermission> IMediaService.GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken) => GetPhotoPermissionAsync(chatId, file);
    Task<AttachmentCaptionSupport> IMediaService.GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken)
        => Task.FromResult(new AttachmentCaptionSupport(true, MaxTextLength));
    Task<SendReceipt> IMediaService.SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken, string? caption)
        => SendPhotoAsync(chatId, file, caption, cancellationToken);

    // Google Voice photos and voicemail audio are kept in the same encrypted, profile-scoped cache, keyed by their
    // account-qualified id, so a voicemail played once plays again at once and without asking Google. A save is made
    // from the same copy instead of downloading it again.
    internal static MediaPlan? PlanOf(MessageAttachment attachment, MediaUse use) => use == MediaUse.Clip || attachment.Id is not { } id ? null
        : new(id, new(ServiceTags.GoogleVoice, GoogleVoiceModels.ParseMedia(id)?.Key, 4), Ahead: use != MediaUse.File);
    // A whole video, played or read for its still. Reading it does not keep it.
    private static MediaPlan? VideoPlanOf(MessageAttachment video) => PlanOf(video, MediaUse.File) is { } plan ? plan with { Keep = MediaKeep.ReadOnly } : null;

    MediaOriginal? IMediaService.Original(MessageAttachment attachment)
    {
        if (!MessageLink.Presentation.Services.BubbleMedia.IsVideo(attachment) || VideoPlanOf(attachment) is not { Lane.Account: { } key } plan) return null;
        bool Active() => accounts.Accounts.Any(account => account.Key == key);
        return Active() ? new(GoogleVoiceAccounts.VideoAccount(key), plan, Active) : null;
    }

    Task<byte[]> IMediaService.ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken, bool inline) => ReadImageAsync(attachment, cancellationToken);
    Task IMediaService.CopyImageToAsync(MessageAttachment attachment, bool inline, Stream destination, CancellationToken cancellationToken) => CopyToAsync(attachment, destination, cancellationToken);
    Task<byte[]> IMediaService.ReadVideoAsync(MessageAttachment video, IMediaShelf shelf, CancellationToken cancellationToken) =>
        shelf.KeptAsync(VideoPlanOf(video)!, video, (into, token) => CopyToAsync(video, into, token), cancellationToken);
    async Task IMediaService.CopyToAsync(MessageAttachment attachment, Stream destination, IMediaShelf shelf, CancellationToken cancellationToken)
        => await destination.WriteAsync(await ReadKeptAsync(attachment, shelf, cancellationToken), cancellationToken);
    private Task<byte[]> ReadKeptAsync(MessageAttachment attachment, IMediaShelf shelf, CancellationToken cancellationToken) =>
        PlanOf(attachment, MediaUse.File) is { } plan ? shelf.KeptAsync(plan, attachment, (into, token) => CopyToAsync(attachment, into, token), cancellationToken)
            : ReadImageAsync(attachment, cancellationToken);
}
