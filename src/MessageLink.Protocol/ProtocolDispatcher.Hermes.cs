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
                // Hermes's own refusal says its words; any other argument check keeps its code, in fixed words.
                catch (ArgumentException refused)
                {
                    throw refused is RefusedException own ? new ProtocolException(new ProtocolError(ProtocolErrorCodes.InvalidRequest, own.Sentence))
                        : Invalid($"Hermes couldn't take this answer. Try again.");
                }
            });
        routes[ProtocolMethods.RepeatsCreate] = Mutation<IRepeatCommands, RepeatCreateParams, RepeatAnswer>(s => s.Repeats, (port, p, ct) => port.CreateAsync(p, ct));
        routes[ProtocolMethods.RepeatsCancel] = Mutation<IRepeatCommands, RepeatCancelParams, RepeatAnswer>(s => s.Repeats, (port, p, ct) => port.CancelAsync(p, ct));
        return routes;
    }
}
