using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// Whether a file's or a recording's control offers to save it. A no is asked again each time its row is drawn again,
// since the service may have connected since. A yes stands until the file itself changes, as the control on screen keeps
// its button through a disconnect and the save says what went wrong.
public sealed class SaveOffer
{
    private readonly Func<MessageAttachment, bool> canSave;

    public SaveOffer(MessageAttachment attachment, Func<MessageAttachment, bool> canSave)
    {
        this.canSave = canSave;
        Attachment = attachment;
        CanSave = canSave(attachment);
    }

    /// <summary>The attachment as its message has it now: what a save takes.</summary>
    public MessageAttachment Attachment { get; private set; }
    public bool CanSave { get; private set; }

    /// <summary>Its row was drawn again. True when what the control shows is out of date.</summary>
    public bool Update(MessageAttachment updated)
    {
        var same = updated == Attachment;
        if (same && (CanSave || !canSave(updated))) return false;
        Attachment = updated;
        CanSave = same || canSave(updated);
        return true;
    }
}
