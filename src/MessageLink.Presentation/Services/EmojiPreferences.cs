namespace MessageLink.Presentation.Services;

// The emoji used last and the skin tone, as this PC keeps them for every emoji picker it has: the composer's in each
// window, and the one that reacts with any emoji. Each holds a copy to draw from, so an emoji joins the list as it is
// saved at that moment and never replaces it with the copy, which another picker may have added to since.
public sealed class EmojiPreferences(PrivateState? state)
{
    private const string Category = "preferences", RecentsRow = "emoji-recents", ToneRow = "emoji-tone";
    // One read and save of the list at a time, whichever picker it is.
    private static readonly SemaphoreSlim saving = new(1, 1);
    private readonly List<string> unsaved = [];
    private string? profile;

    /// <summary>The emoji used last, newest first.</summary>
    public IReadOnlyList<string> Recents { get; private set; } = [];
    public int Tone { get; private set; }

    /// <summary>Reads what is saved now. True when it is not what was held; a read that fails leaves that as it is.</summary>
    public async Task<bool> LoadAsync()
    {
        if (state is null) return false;
        await saving.WaitAsync();
        try
        {
            if (await state.ProfileAsync() is not { } owner) return false;
            profile = owner;
            var recents = WithUnsaved(await state.ReadAsync<string[]>(owner, Category, RecentsRow));
            var tone = Math.Clamp(await state.ReadAsync<int>(owner, Category, ToneRow), 0, EmojiCatalog.ToneCount - 1);
            if (tone == Tone && recents.SequenceEqual(Recents)) return false;
            (Recents, Tone) = (recents, tone);
            return true;
        }
        catch (Exception) { return false; }
        finally { saving.Release(); }
    }

    /// <summary>An emoji was used: it is first among the held ones at once, and then among the saved ones.</summary>
    public async Task UseAsync(string glyph)
    {
        Recents = EmojiRecents.Add(Recents, glyph);
        if (state is null || profile is not { } owner) return;
        unsaved.Add(glyph);
        await saving.WaitAsync();
        try
        {
            if (unsaved.Count == 0) return;
            IEnumerable<string>? saved = Recents;
            // A list that cannot be read is written over with the held one, or it would never be saved again.
            try { saved = await state.ReadAsync<string[]>(owner, Category, RecentsRow); } catch (Exception) { }
            Recents = WithUnsaved(saved);
            var joining = unsaved.Count;
            await state.WriteAsync(owner, Category, RecentsRow, Recents);
            unsaved.RemoveRange(0, joining);
        }
        catch (Exception) { }
        finally { saving.Release(); }
    }

    public async Task ChooseToneAsync(int tone)
    {
        Tone = tone;
        if (state is null || profile is null) return;
        try { await state.WriteAsync(profile, Category, ToneRow, tone); } catch (Exception) { }
    }

    private string[] WithUnsaved(IEnumerable<string>? saved) => unsaved.Aggregate(EmojiRecents.Clean(saved), EmojiRecents.Add);
}
