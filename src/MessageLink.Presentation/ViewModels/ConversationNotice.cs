namespace MessageLink.Presentation.ViewModels;

// The bar shows the latest warning. A length or storage warning can temporarily cover another one,
// including a refusal from the very same composer. Each clears only when its own condition ends.
public sealed class ConversationNotice
{
    private enum Kind { Status, Length, Draft }
    private readonly List<(Kind Kind, object Owner, string Text)> active = [];
    private string lastLengthHint = "", lastDraftWarning = "";
    public object? Owner => active.Count == 0 ? null : active[^1].Owner;
    public string Message => active.Count == 0 ? "" : active[^1].Text;

    public void Dismiss()
    {
        if (active.Count != 0) active.RemoveAt(active.Count - 1);
    }

    public void ChangeConversation()
    {
        active.Clear();
        lastLengthHint = lastDraftWarning = "";
    }

    public bool Show(object owner, string text) => Set(Kind.Status, owner, text);
    public bool Clear(object owner) => Show(owner, "");

    public bool Update(INoticeSource source, string? property)
    {
        if (property == nameof(INoticeSource.Status)) return Show(source, source.StatusIsAdvisory ? "" : source.Status);
        if (source is not ComposerViewModel composer) return false;
        if (property == nameof(composer.DraftStorageStatus))
        {
            // A successful save here can leave another chat unsaved. Don't repeat a dismissed warning on each save.
            var warning = composer.DraftSaveWarning;
            if (warning == lastDraftWarning) return false;
            lastDraftWarning = warning;
            return Set(Kind.Draft, composer, warning);
        }
        if (property is not (nameof(composer.LengthHint) or nameof(composer.IsEditing) or nameof(composer.IsReady))) return false;
        if (property == nameof(composer.IsReady) && composer.IsReady) return false; // Wait for the new route's length limit.
        var hint = composer.IsReady && !composer.IsEditing ? composer.LengthHint : "";
        // A keystroke raises LengthHint even when nothing changed. Respect a dismissal until the text fits again.
        if (hint == lastLengthHint) return false;
        lastLengthHint = hint;
        return Set(Kind.Length, composer, hint);
    }

    private bool Set(Kind kind, object owner, string text)
    {
        for (var i = 0; i < active.Count; i++)
        {
            var previous = active[i];
            if (previous.Kind != kind) continue;
            if (string.IsNullOrWhiteSpace(text))
            {
                if (!ReferenceEquals(previous.Owner, owner)) return false;
                active.RemoveAt(i);
                return i == active.Count;
            }
            active.RemoveAt(i);
            break;
        }
        if (string.IsNullOrWhiteSpace(text)) return false;
        active.Add((kind, owner, text));
        return true;
    }
}
