using MessageLink.Core.Services;

namespace MessageLink.Protocol;

// Hermes's methods (ProtocolMethods.Hermes.cs).
public sealed partial class ProtocolDispatcher
{
    private static Dictionary<string, Route> AddHermesRoutes(Dictionary<string, Route> routes)
    {
        routes[ProtocolMethods.AccountsHermesNewConversation] = AccountMutation<IHermesAccount, HermesChatParams, Done>(s => s.HermesAccount,
            async (port, p, ct) =>
            {
                if (!HermesIds.Owns(p.ChatId)) throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, $"That isn't a Hermes conversation."));
                await port.NewConversationAsync(p.ChatId, ct).ConfigureAwait(false);
                return new Done();
            });
        routes[ProtocolMethods.AccountsHermesAnswerApproval] = AccountMutation<IHermesAccount, HermesApprovalParams, HermesApprovalAnswer>(
            s => s.HermesAccount, async (port, p, ct) =>
            {
                if (!HermesIds.Owns(p.ChatId) || HermesIds.ProfileOf(p.MessageId) != HermesIds.ProfileOf(p.ChatId))
                    throw new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, $"That isn't a Hermes conversation."));
                try { return new HermesApprovalAnswer(await port.AnswerApprovalAsync(p.ChatId, p.MessageId, p.Approve, ct).ConfigureAwait(false)); }
                // Hermes's own refusal, certainly not taken: in its words, as a send's is, since those say what to do and invalid_request's are never shown.
                catch (RefusedException refused) { throw new SendException(false, refused.Sentence); }
                catch (ArgumentException) { throw Invalid($"Hermes couldn't take this answer. Try again."); }
            });
        routes[ProtocolMethods.RepeatsCreate] = Mutation<IRepeatCommands, RepeatCreateParams, RepeatAnswer>(s => s.Repeats, (port, p, ct) => port.CreateAsync(p, ct));
        routes[ProtocolMethods.RepeatsCancel] = Mutation<IRepeatCommands, RepeatCancelParams, RepeatAnswer>(s => s.Repeats, (port, p, ct) => port.CancelAsync(p, ct));
        return routes;
    }
}
