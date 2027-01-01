using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Texts sent during an upload, as a window queues them (ConversationView.QueueAfterUploadAsync): each leaves its box now
// and waits for what was queued before it. Returned runs in the turn a text is given back after an upload that failed.
internal sealed class UploadQueue(Outbox outbox, string chatId, Task<bool> upload, Action? returned = null)
{
    private Task<bool> tail = upload;

    public async Task SendAsync(ComposerViewModel composer, string text)
    {
        composer.Text = text;
        using var words = composer.LeaveWords()!;
        var after = tail;
        (var localId, tail) = outbox.SendAfter(chatId, words.Text, after);
        if (!words.Take(() => outbox.Withhold(localId)) || composer.Text != "") throw new InvalidOperationException("The text didn't leave the box.");
        _ = composer.FlushDraftAsync(chatId);
        if (await after || !words.GiveBack()) return;
        returned?.Invoke();
    }
}
