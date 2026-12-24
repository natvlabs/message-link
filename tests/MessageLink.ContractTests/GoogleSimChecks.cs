using MessageLink.App.Services.GoogleMessages;
using static Waits;

// Which SIM a dual-SIM phone sends a Google Messages conversation from, as the composer's chip names it. The helper
// lists the SIMs by participant id (sims.go, with its own Go tests); this is what the app does with the list.
internal static class GoogleSimChecks
{
    public static async Task RunAsync()
    {
        Sims();
        await FollowsTheHelperAsync();
        Chip();
    }

    private static void Sims()
    {
        var sims = new GoogleSims();
        using (var dual = Parse("""{"sims":[{"id":"p1","slot":1,"carrier":"Carrier A","color":"#1A2B3C"},{"id":"p2","slot":2}]}"""))
            Check(sims.Apply(dual.RootElement) && sims.Count == 2);
        Check(sims.For("p1") == new GoogleSim("SIM 1 · Carrier A", "#1A2B3C") && sims.For("p2") == new GoogleSim("SIM 2", null));
        Check(sims.For("p3") is null && sims.For(null) is null && sims.For("") is null);
        Check(sims.For("p2")!.Hint == "Sends from SIM 2. Change the SIM for this conversation on your phone.");
        Console.WriteLine("PASS Google SIMs: a dual-SIM phone names each conversation's SIM by place and carrier");

        // The same list again changes nothing, so open composers are not redrawn for it.
        using (var again = Parse("""{"sims":[{"id":"p2","slot":2},{"id":"p1","slot":1,"carrier":"Carrier A","color":"#1A2B3C"}]}"""))
            Check(!sims.Apply(again.RootElement));
        // A single SIM is nothing to tell apart, and an empty list clears what was shown.
        using (var single = Parse("""{"sims":[{"id":"p1","slot":1,"carrier":"Carrier A"}]}"""))
            Check(sims.Apply(single.RootElement) && sims.Count == 0 && sims.For("p1") is null);
        using (var dual = Parse("""{"sims":[{"id":"p1","slot":1},{"id":"p2","slot":2}]}""")) sims.Apply(dual.RootElement);
        using (var empty = Parse("""{"sims":[]}""")) Check(sims.Apply(empty.RootElement) && sims.Count == 0);
        // A new pairing forgets the old phone's SIMs, and says so only when there were some.
        using (var dual = Parse("""{"sims":[{"id":"p1","slot":1},{"id":"p2","slot":2}]}""")) sims.Apply(dual.RootElement);
        Check(sims.Forget() && !sims.Forget() && sims.Count == 0);
        Console.WriteLine("PASS Google SIMs: one SIM or none shows nothing, and a new pairing starts over");

        // Anything malformed is left out rather than shown: no id, a place out of range, a colour that is not #RRGGBB,
        // or an answer that is not a list at all.
        using (var odd = Parse("""{"sims":[{"id":"","slot":1},{"id":"p1","slot":0},{"id":"p2","slot":9},{"id":"p3","slot":1,"color":"red"},{"id":"p4","slot":2,"color":"#12345"},"x",{"slot":2}]}"""))
        {
            Check(sims.Apply(odd.RootElement) && sims.Count == 2);
            Check(sims.For("p3") == new GoogleSim("SIM 1", null) && sims.For("p4") == new GoogleSim("SIM 2", null));
        }
        foreach (var bad in new[] { """{"sims":{}}""", """{}""", """[]""", "null" })
            using (var parsed = Parse(bad)) Check(!sims.Apply(parsed.RootElement) && sims.Count == 2);
        Console.WriteLine("PASS Google SIMs: a malformed SIM is left out and a malformed list changes nothing");

        // A SIM's own number never reaches the chip, even where a renamed SIM carries it as its carrier name.
        Check(GoogleSims.Label(2, "+1 555 010 0001") == "SIM 2" && GoogleSims.Label(1, "Home 5550100") == "SIM 1");
        Check(GoogleSims.Label(1, "Work 5G") == "SIM 1 · Work 5G" && GoogleSims.Label(1, "  \u0007Carrier  ") == "SIM 1 · Carrier");
        Check(GoogleSims.Label(1, new string('x', 40)) == "SIM 1 · " + new string('x', 32) && GoogleSims.Label(3, null) == "SIM 3");
        Check(GoogleSims.Color("#a1b2c3") == "#A1B2C3" && GoogleSims.Color("a1b2c3") is null && GoogleSims.Color("#zzzzzz") is null && GoogleSims.Color(null) is null);
        Console.WriteLine("PASS Google SIMs: a carrier name that looks like a number is never shown");
    }

    // The account answers with the SIM the conversation sends from once the helper has said the phone's SIMs, and says
    // so to an open composer, both when the list comes and when it goes.
    private static async Task FollowsTheHelperAsync()
    {
        await using var rig = new GoogleAccountRig(firstAccount: true);
        var changes = 0;
        rig.Google.SimsChanged += (_, _) => Interlocked.Increment(ref changes);
        await rig.SaveSessionAsync();
        rig.Answer("ui.chatList", parameters => Task.FromResult<object?>(parameters.TryGetProperty("folder", out _) ? Array.Empty<GoogleChat>()
            : new[] { new GoogleChat("42", "Synthetic", [], "", DateTimeOffset.UnixEpoch, false, false, OutgoingId: "p2") }));
        await Within(rig.Google.GetChatsAsync());
        Check(rig.Google.SimFor("google-direct:42") is null && changes == 0);
        rig.Say("sims", new { sims = new[] { new { id = "p1", slot = 1, carrier = "Carrier A" }, new { id = "p2", slot = 2, carrier = "Carrier B" } } });
        await Until(() => changes == 1, "the phone's SIMs");
        Check(rig.Google.SimFor("google-direct:42")?.Label == "SIM 2 · Carrier B" && rig.Google.SimFor("google-direct:43") is null);
        rig.Say("sims", new { sims = Array.Empty<object>() });
        await Until(() => changes == 2, "the phone's SIMs going");
        Check(rig.Google.SimFor("google-direct:42") is null);
        Console.WriteLine("PASS Google SIMs: the helper's sims event names the SIM a conversation sends from, and an open composer hears each change");
    }

    // The chip asks for the conversation a send goes to, which in a merged conversation is not the one on screen.
    private static void Chip()
    {
        var view = Source("src/MessageLink.App/ConversationView.SimChip.cs");
        Check(view.Contains("GoogleAccount?.SimFor(History.SendChat?.Id)", StringComparison.Ordinal) && view.Contains("google.SimsChanged -= Changed", StringComparison.Ordinal));
        Console.WriteLine("PASS Google SIMs: the composer's chip names the SIM of the conversation a send goes to");
    }

    private static System.Text.Json.JsonDocument Parse(string json) => System.Text.Json.JsonDocument.Parse(json);

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Google SIM assertion failed at line {line}");
    }
}
