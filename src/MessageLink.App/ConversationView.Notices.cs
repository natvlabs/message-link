using System.ComponentModel;
using MessageLink.Presentation.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private readonly ConversationNotice notice = new();
    private Button? recordingAction;
    private void InitializeNotices()
    {
        Composer.PropertyChanged += NoticeChanged;
        Transfers.PropertyChanged += NoticeChanged;
        Actions.PropertyChanged += NoticeChanged;
        History.PropertyChanged += NoticeChanged;
        void Closing(InfoBar bar, InfoBarClosingEventArgs args)
        {
            if (args.Reason != InfoBarCloseReason.CloseButton) return;
            notice.Dismiss();
            if (notice.Owner is null) return;
            args.Cancel = true;
            SetNoticeContent();
            NoteNotice();
        }
        ComposerNotice.Closing += Closing;
        var watch = ComposerNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => NoteNotice());
        OnClose(() =>
        {
            Composer.PropertyChanged -= NoticeChanged; Transfers.PropertyChanged -= NoticeChanged;
            Actions.PropertyChanged -= NoticeChanged; History.PropertyChanged -= NoticeChanged;
            ComposerNotice.Closing -= Closing;
            ComposerNotice.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, watch);
        });
    }

    // When a notice in the conversation appears, whose it is, and how long it stays: one that is gone within seconds is
    // a blink, which is otherwise invisible in the logs. Which source only; the wording is not written.
    private (object Owner, long At)? noticeShown;
    private void NoteNotice()
    {
        var owner = ComposerNotice.IsOpen ? notice.Owner : null;
        if (ReferenceEquals(owner, noticeShown?.Owner)) return;
        if (noticeShown is { } shown)
            MessageLink.App.Services.AppLog.Write($"conversation notice closed source={NoticeSource(shown.Owner)} shown_ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(shown.At).TotalMilliseconds}");
        noticeShown = owner is null ? null : (owner, System.Diagnostics.Stopwatch.GetTimestamp());
        if (owner is not null)
            MessageLink.App.Services.AppLog.Write($"conversation notice shown source={NoticeSource(owner)} google={IsGoogleSend} after_launch_ms={(long)MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch.TotalMilliseconds}");
    }
    private string NoticeSource(object owner) =>
        ReferenceEquals(owner, History) ? "history" : ReferenceEquals(owner, Composer) ? "composer" : ReferenceEquals(owner, Transfers) ? "transfers" : ReferenceEquals(owner, Actions) ? "actions" :
        ReferenceEquals(owner, RouteNoticeOwner) ? "route" : ReferenceEquals(owner, recordingNotice) ? "recording" : "other";

    private void NoticeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed) return;
        // The send route can restore a draft and finish checking it before ActiveChatChanged runs.
        if (sender == History && args.PropertyName == nameof(History.ActiveChatId))
        {
            notice.ChangeConversation();
            recordingAction = null;
            ApplyNotice();
            return;
        }
        if (sender == Transfers && args.PropertyName == nameof(Transfers.IsBusy) && Transfers.IsBusy)
        { if (notice.Clear(Transfers)) ApplyNotice(); return; }
        // Message actions are shared by every window; their feedback belongs where the action was taken.
        if (sender == Actions && !windowActive) return;
        if (sender is INoticeSource source && notice.Update(source, args.PropertyName)) ApplyNotice();
    }

    private void ShowNotice(object owner, string message)
    {
        if (notice.Show(owner, message)) ApplyNotice();
    }

    private void SetNoticeContent()
    {
        ComposerNotice.Message = notice.Message;
        ComposerNotice.ActionButton = ReferenceEquals(notice.Owner, recordingNotice) ? recordingAction : null;
    }

    private void ApplyNotice()
    {
        SetNoticeContent();
        ComposerNotice.IsOpen = notice.Owner is not null;
        NoteNotice(); // An open bar changing hands raises nothing.
    }
}
