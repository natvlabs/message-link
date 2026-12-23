using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A command Hermes holds for approval (protocol 32): the card in place of the bubble, and its two answers. Approve runs the command once; Deny refuses it.
// Approve waits until the command has been in view in the conversation (AgentApprovals.Read); this view only reports what its box shows.
// The answer goes to the server, which answers Hermes and redraws the card on every device from the request's new state; a refusal is said on the card.
public sealed partial class MessageBubble
{
    // The row whose command the box is reporting on, whether the box has been at its top (a recycled row's box keeps the last command's place until it has
    // been laid out again, and that place says nothing about this one), and what it was last told.
    private MessageItemViewModel? measured;
    private bool measuredFromTop;
    private CommandBox? told;
    // The part of the box inside everything that scrolls around it, in the box's own units.
    private Windows.Foundation.Rect? commandVisible;

    // Called from UpdateAppearance. The card is loaded only for a request, and a recycled row that held one hides it.
    private void UpdateApprovalCard()
    {
        if (DataContext is not MessageItemViewModel { IsApprovalRequest: true } row)
        {
            if (ApprovalCard is not null) ApprovalCard.Visibility = Visibility.Collapsed;
            return;
        }
        if (ApprovalCard is null)
        {
            FindName(nameof(ApprovalCard));
            ApprovalCommandBox.LayoutUpdated += (_, _) => CommandLaidOut();
            ApprovalCommandBox.ViewChanged += (_, _) => CommandLaidOut();
            ApprovalCommandBox.EffectiveViewportChanged += (_, change) => { commandVisible = change.EffectiveViewport; CommandLaidOut(); };
        }
        ApprovalCard!.Visibility = Visibility.Visible;
        if (!ReferenceEquals(row, measured))
        {
            (measured, measuredFromTop, told) = (row, false, null);
            ApprovalCommandBox.ChangeView(null, 0, null, disableAnimation: true);
        }
        // The safer answer leads: Approve unless Hermes's own safety check advised against the command (or it was cut short, when Deny is all there is).
        var accent = ThemeResources.Style("AccentButtonStyle");
        if (row.ApprovalAdvised || row.ApprovalCut) { ApproveButton.ClearValue(StyleProperty); DenyButton.Style = accent; }
        else { ApproveButton.Style = accent; DenyButton.ClearValue(StyleProperty); }
    }

    // Tells the row what of its command is in view, once its own text has been laid out from the top and while the conversation is displayed: it is laid
    // out in a minimized window and behind a switch too. Said to the row after the layout pass, which its redraw would otherwise run inside.
    internal void CommandLaidOut()
    {
        if (measured is not { IsApprovalRequest: true } row || !ReferenceEquals(DataContext, row) || commandVisible is not { } visible
            || ApprovalCommandBox.ExtentHeight <= 0 || ApprovalCommandBox.ViewportHeight <= 0) return;
        measuredFromTop |= ApprovalCommandBox.VerticalOffset <= 1;
        if (!measuredFromTop) return;
        var box = new CommandBox(ApprovalCommandBox.ExtentHeight, ApprovalCommandBox.ViewportHeight, ApprovalCommandBox.VerticalOffset, visible.Top, visible.Bottom);
        if (told == box || OwningView() is not { IsDisplayed: true }) return;
        told = box;
        DispatcherQueue.TryEnqueue(() =>
        {
            row.CommandInView(box);
            if (ReferenceEquals(measured, row)) ApprovalMoreButton.Content = AgentApprovals.AtEnd(box) ? AgentApprovals.BackToTopLabel : AgentApprovals.ShowMoreLabel;
        });
    }

    // The command's next part, or from its end its start, brought into view in its box and in the conversation. The button holds the focus, however it
    // was pressed: the conversation takes a request to scroll only from what has it (Message_BringIntoViewRequested).
    private void ApprovalMore_Click(object sender, RoutedEventArgs args)
    {
        if (told is not { } box) return;
        OwningView()?.ScrollForReader();
        if (ApprovalMoreButton.FocusState == FocusState.Unfocused) ApprovalMoreButton.Focus(FocusState.Programmatic);
        var (top, bottom) = AgentApprovals.Next(box);
        ApprovalCommandText.StartBringIntoView(new() { TargetRect = new(0, top, 1, bottom - top), AnimationDesired = true });
    }

    private void ApproveCommand_Click(object sender, RoutedEventArgs args) => _ = AnswerApprovalAsync(approve: true);
    private void DenyCommand_Click(object sender, RoutedEventArgs args) => _ = AnswerApprovalAsync(approve: false);

    private async Task AnswerApprovalAsync(bool approve)
    {
        if (DataContext is not MessageItemViewModel row || !row.BeginApprovalAnswer(approve)) return;
        var message = row.Message;
        string? error = null;
        try
        {
            var state = await App.Ports.Hermes.AnswerApprovalAsync(message.ChatId, message.Id, approve);
            MessageLink.App.Services.AppLog.Write($"hermes approval answer from=window choice={(approve ? "once" : "deny")} state={state}");
            if (state is not (MessageLink.Core.Messaging.AgentApprovalStates.Approved or MessageLink.Core.Messaging.AgentApprovalStates.Denied)) error = AgentApprovals.Outcome(state);
        }
        catch (Exception exception)
        {
            MessageLink.App.Services.AppLog.Write($"hermes approval answer from=window choice={(approve ? "once" : "deny")} outcome=failed error={exception.GetType().Name}");
            // The server's sentence when it gave one (Hermes unreachable, the profile not set up); otherwise the outcome is unknown, which the card says
            // once the server reports it.
            error = exception switch
            {
                MessageLink.Protocol.ProtocolException { Error.Message.Text: { Length: > 0 } said } => said,
                ArgumentException { Message: { Length: > 0 } refused } => refused,
                _ => "Couldn't send your answer. Try again.",
            };
        }
        finally { row.EndApprovalAnswer(error); }
    }
}
