using System.Globalization;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class EmojiCatalogChecks
{
    public static async Task RunAsync()
    {
        Check(EmojiCatalog.Groups.Count == 8 && EmojiCatalog.Groups.All(group => group.Emoji.Count > 0));
        Check(EmojiCatalog.All.Count > 600);
        // Every entry parsed into three usable parts. A line the parser could not read is silently dropped, so the
        // only way to notice a malformed one is to insist nothing is blank.
        foreach (var emoji in EmojiCatalog.All)
        {
            Check(emoji.Glyph.Length > 0 && !emoji.Glyph.Contains('|') && !emoji.Glyph.StartsWith('~'));
            Check(emoji.Name.Length > 1 && emoji.Keywords.Length > 0);
            Check(!emoji.Name.Contains('|') && !emoji.Keywords.Contains('|'));
            // A glyph is emoji, not stray text from a mis-split line: its first scalar is a symbol well above the
            // Latin range, except for the keycaps, which really are built from a digit or a hash.
            var first = char.ConvertToUtf32(emoji.Glyph, 0);
            Check(first >= 0x2000 || emoji.Name.StartsWith("keycap", StringComparison.Ordinal));
        }
        // Names are unique, so search results and recents never show two entries a person cannot tell apart.
        Check(EmojiCatalog.All.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == EmojiCatalog.All.Count);
        Check(EmojiCatalog.All.Select(e => e.Glyph).Distinct(StringComparer.Ordinal).Count() == EmojiCatalog.All.Count);
        Console.WriteLine("PASS Every curated emoji has a glyph, a name and search terms, and none repeat");

        // Whole words come before anything merely containing the term: "car" is the car, not the carrot.
        var car = EmojiCatalog.Search("car");
        Check(car.Count > 0 && car[0].Name == "automobile");
        Check(EmojiCatalog.Search("thumbs up")[0].Glyph == "\U0001F44D");
        Check(EmojiCatalog.Search("lol")[0].Glyph is "😂" or "🤣");
        Check(EmojiCatalog.Search("PIZZA")[0].Name == "pizza");
        Check(EmojiCatalog.Search("  heart  ")[0].Name == "red heart");
        Check(EmojiCatalog.Search("").Count == 0 && EmojiCatalog.Search("   ").Count == 0);
        Check(EmojiCatalog.Search("zzzzzzq").Count == 0);
        Check(EmojiCatalog.Search("a").Count <= EmojiCatalog.SearchLimit);
        Console.WriteLine("PASS Emoji search prefers whole words, ignores case and surrounding space, and is bounded");

        // A skin tone goes after the base scalar and replaces a variation selector, so the sequence stays valid.
        var thumb = EmojiCatalog.All.First(e => e.Name == "thumbs up");
        Check(thumb.Tonable && EmojiCatalog.WithTone(thumb, 3) == "\U0001F44D\U0001F3FD");
        Check(EmojiCatalog.WithTone(thumb, 0) == thumb.Glyph);
        var pointing = EmojiCatalog.All.First(e => e.Name == "index pointing up");
        Check(pointing.Glyph == "☝️" && EmojiCatalog.WithTone(pointing, 5) == "☝\U0001F3FF");
        var raising = EmojiCatalog.All.First(e => e.Name == "person raising hand");
        Check(EmojiCatalog.WithTone(raising, 2) == "\U0001F64B\U0001F3FC");
        // An entry that takes no tone is left alone even when a tone is chosen.
        var pizza = EmojiCatalog.All.First(e => e.Name == "pizza");
        Check(!pizza.Tonable && EmojiCatalog.WithTone(pizza, 4) == pizza.Glyph);
        // Out-of-range tones change nothing rather than producing a broken sequence.
        Check(EmojiCatalog.WithTone(thumb.Glyph, -1) == thumb.Glyph && EmojiCatalog.WithTone(thumb.Glyph, 99) == thumb.Glyph);
        Check(EmojiCatalog.WithTone("", 3) == "");
        for (var tone = 0; tone < EmojiCatalog.ToneCount; tone++)
            Check(EmojiCatalog.ToneSample(tone).Length > 0);
        Console.WriteLine("PASS Skin tones apply after the base scalar and only to entries that accept them");

        // A remembered glyph finds its name back, whatever tone it was inserted with.
        Check(EmojiCatalog.Find("\U0001F44D\U0001F3FD")?.Name == "thumbs up");
        Check(EmojiCatalog.Find("\U0001F44D")?.Name == "thumbs up");
        Check(EmojiCatalog.Find("☝\U0001F3FF")?.Name == "index pointing up");
        Check(EmojiCatalog.Find("❤️")?.Name == "red heart");
        // The middle finger, found by name and with a tone.
        Check(EmojiCatalog.Search("middle finger")[0].Glyph == "\U0001F595" && EmojiCatalog.Find("\U0001F595\U0001F3FE")?.Name == "middle finger");
        Check(EmojiCatalog.Find("") is null && EmojiCatalog.Find("not an emoji") is null);
        Console.WriteLine("PASS A remembered emoji finds its catalog entry back, tone and variation selector aside");

        // Recents: newest first, no repeats, bounded, and a blank never enters the list.
        var recents = EmojiRecents.Add(null, "\U0001F600");
        recents = EmojiRecents.Add(recents, "\U0001F602");
        recents = EmojiRecents.Add(recents, "\U0001F600");
        Check(recents.SequenceEqual(["\U0001F600", "\U0001F602"]));
        Check(EmojiRecents.Add(recents, "  ").SequenceEqual(recents));
        Check(EmojiRecents.Add(null, "").Length == 0);
        var many = Enumerable.Range(0, EmojiRecents.Limit + 20).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var capped = EmojiRecents.Add(many, "newest");
        Check(capped.Length == EmojiRecents.Limit && capped[0] == "newest" && capped[1] == "0");
        Check(EmojiRecents.Clean(["a", "a", null!, "  ", "b"]).SequenceEqual(["a", "b"]));
        Console.WriteLine("PASS Recent emoji stay newest-first, distinct and bounded");
        await SharedAsync();
    }
    // The composer's picker in each window and the reactions' one keep one list between them.
    private static async Task SharedAsync()
    {
        const string profile = "emoji-profile";
        var store = new HeldState();
        var state = new PrivateState(store, () => Task.FromResult<string?>(profile));
        Task<string[]?> SavedAsync() => state.ReadAsync<string[]>(profile, "preferences", "emoji-recents");
        await state.WriteAsync(profile, "preferences", "emoji-recents", new[] { "a" });
        EmojiPreferences composer = new(state), reactions = new(state), window = new(state);
        foreach (var picker in new[] { composer, reactions, window }) Check(await picker.LoadAsync() && picker.Recents.SequenceEqual(["a"]));
        await reactions.UseAsync("b");
        await composer.UseAsync("c");
        Check((await SavedAsync())!.SequenceEqual(["c", "b", "a"]) && composer.Recents.SequenceEqual(["c", "b", "a"]));
        // Opened again, a picker has what the others used and the tone they chose, and says whether anything is new.
        await composer.ChooseToneAsync(3);
        Check(await window.LoadAsync() && window.Recents.SequenceEqual(["c", "b", "a"]) && window.Tone == 3);
        Check(!await window.LoadAsync());
        // Used one straight after another, in two windows at once, before any is saved: all are kept, and each picker has
        // its own at once.
        store.HoldReads = new();
        var together = new[] { composer.UseAsync("d"), window.UseAsync("e"), composer.UseAsync("f") };
        Check(composer.Recents.Take(2).SequenceEqual(["f", "d"]) && window.Recents[0] == "e" && !together.Any(use => use.IsCompleted));
        store.HoldReads.SetResult();
        await Task.WhenAll(together);
        Check((await SavedAsync())!.Order(StringComparer.Ordinal).SequenceEqual(["a", "b", "c", "d", "e", "f"]));
        // A list that cannot be read is replaced by what is held, as one that was never there; a failed read when opening keeps it.
        var row = PrivateState.KeyOf(profile, "preferences", "emoji-recents");
        await composer.LoadAsync();
        store.Rows.Unreadable.Add(row);
        Check(!await composer.LoadAsync() && composer.Recents.Count == 6 && composer.Tone == 3);
        await composer.UseAsync("g");
        store.Rows.Unreadable.Clear();
        Check((await SavedAsync())!.Length == 7 && composer.Recents[0] == "g");
        // A save that failed is made with the next one.
        store.Rows.FailWrites.Add(row);
        await composer.UseAsync("h");
        store.Rows.FailWrites.Clear();
        await composer.UseAsync("i");
        Check((await SavedAsync())!.Take(3).SequenceEqual(["i", "h", "g"]));
        // Nothing to save to: the picker still has what was used in it.
        var alone = new EmojiPreferences(null);
        await alone.UseAsync("z");
        Check(!await alone.LoadAsync() && alone.Recents.SequenceEqual(["z"]));
        Console.WriteLine("PASS Every emoji picker adds to one saved list, whatever another one saved since it was read");
    }
    // Reads wait here until the check lets them go.
    private sealed class HeldState : IPrivateStateStore
    {
        public MemoryState Rows { get; } = new();
        public TaskCompletionSource? HoldReads { get; set; }
        public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            if (HoldReads is { } held) await held.Task;
            return await Rows.ReadAsync(key, cancellationToken);
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) => Rows.WriteAsync(key, value, cancellationToken);
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Rows.DeleteAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Rows.KeysAsync(prefix, cancellationToken);
    }
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!value) throw new Exception($"Emoji catalog check failed at line {line}"); }
}
