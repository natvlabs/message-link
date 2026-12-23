using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Conversations in their own windows. The main window shows such a conversation as any other when it is selected, and it can
// be written in either window: its draft, reply and staged attachments are the same in both (ComposerDrafts,
// StagedAttachments), while an edit, a recording and the typing notice belong to the window they began in.
public sealed partial class MainWindow
{
    // What the conversation view treats as covered: it must not mark messages read or accept drops behind these.
    private bool ConversationObscured() => closed || dialogOpen || SettingsHost.Visibility == Visibility.Visible || WelcomeShown ||
        photoWindow is not null || NewChatHost.Visibility == Visibility.Visible || ConversationPane.Visibility != Visibility.Visible;

    // The person closed what covered the conversation to go back to it: Settings' close, New chat's Cancel, the viewer. Taking a cover
    // away moves nothing in the conversation, so a message that arrived behind it was never considered for a read. A cover closed on the way
    // somewhere else (opening another conversation closes Settings or New chat first) asks nothing: a read then was the left conversation's,
    // and Google's undoes its Mark unread at once. A dialog's own closing reaches the view through its gate.
    private void ReturnedToConversation()
    {
        if (!ConversationObscured()) Conversation.Uncovered();
    }

    // The list row carries the latest local pin/mute state; fall back to the open conversation.
    private ChatSummary? SelectedChat() => History.ActiveChatId is { } id
        ? Chats.Chats.FirstOrDefault(row => row.Chat.Id == id)?.Chat ?? History.CurrentChat : null;

    private void ShowConversationMenu(FrameworkElement anchor)
    {
        if (SelectedChat() is { } chat)
            BuildChatMenu(chat, Root.XamlRoot).ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    // The ⋯ menu of a conversation window, built here so both windows offer the same actions.
    internal void ShowWindowChatMenu(ConversationWindow window, FrameworkElement anchor)
    {
        if (closed) return;
        var chat = Chats.Chats.FirstOrDefault(row => row.Chat.Id == window.ChatId)?.Chat ?? window.View.History.CurrentChat;
        if (chat is not null)
            BuildChatMenu(chat, anchor.XamlRoot, window).ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    // A conversation window's Ctrl+F: the search dialog scoped to its conversation, on its own screen.
    internal async Task SearchInWindowAsync(ConversationWindow window)
    {
        if (closed || window.Content?.XamlRoot is not { } root) return;
        AppLog.Write("shortcut search scope=conversation");
        await OpenSearchAsync(chatId: window.ChatId, dialogRoot: root);
    }

    // A conversation window's Ctrl+Shift+M and Ctrl+Shift+P, through the same local preference as the menu. Returns the
    // word to show ("Muted", "Unpinned" ...) once it is saved, or null when nothing changed.
    internal async Task<string?> ToggleWindowChatSettingAsync(ConversationWindow window, ChatSetting setting)
    {
        if (closed) return null;
        var chat = Chats.Chats.FirstOrDefault(row => row.Chat.Id == window.ChatId)?.Chat ?? window.View.History.CurrentChat;
        if (chat is null) return null;
        if (await WithPreferencesAsync(preferences => preferences.ToggleAsync(chat, setting)) is not { } toggled) return null;
        return PreferenceShown(toggled.Result) ? toggled.Word : null;
    }

    private void OpenCurrentInNewWindow()
    {
        if (SelectedChat() is { } chat) OpenInNewWindow(chat);
    }

    internal void OpenInNewWindow(ChatSummary chat)
    {
        if (!closed) conversationWindows.Open(chat);
    }

    internal async Task MoveToMainWindowAsync(string chatId)
    {
        await conversationWindows.CloseAsync(chatId);
        // Closing waits for an attachment or dialog in that window to finish.
        if (closed || conversationWindows.IsOpen(chatId)) return;
        BringToFront();
        await OpenChatByIdAsync(chatId);
    }
}
