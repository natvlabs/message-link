namespace MessageLink.Presentation.Services;

/// <summary>
/// One composer's own attachment operations under way: picking, pasting, reading, saving, sending, scheduling. Its window stays open for them. Each holds
/// from <see cref="Begin"/> until its own handle is disposed, so one ending never ends another's. What is on its way in a conversation, whichever window
/// started it, is StagedAttachments' to say.
/// </summary>
public sealed class AttachmentHolds
{
    private readonly List<Hold> holds = [];

    /// <summary>Raised when an operation begins or ends.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether any operation is under way.</summary>
    public bool IsBusy => holds.Count > 0;

    /// <summary>An operation begins; it holds until the handle is disposed (once: a second dispose does nothing).</summary>
    public IDisposable Begin()
    {
        var hold = new Hold(this);
        holds.Add(hold);
        Changed?.Invoke(this, EventArgs.Empty);
        return hold;
    }

    private void End(Hold hold)
    {
        if (holds.Remove(hold)) Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Hold(AttachmentHolds owner) : IDisposable
    {
        public void Dispose() => owner.End(this);
    }
}
