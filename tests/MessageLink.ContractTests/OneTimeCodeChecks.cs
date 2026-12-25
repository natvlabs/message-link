using System.Text.Json;
using MessageLink.Presentation.Services;

// Copy code: which synthetic texts offer a one-time code, and which do not, from Fixtures/one-time-code-cases.json, which the phone's OneTimeCodeTest
// reads too. Every sample is made up; none is a real message.
internal static class OneTimeCodeChecks
{
    public static Task RunAsync()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "one-time-code-cases.json")));
        var offered = file.RootElement.GetProperty("offered").EnumerateArray().Select(item => (Text: item.GetProperty("text").GetString(), Code: item.GetProperty("code").GetString())).ToArray();
        var passedOver = file.RootElement.GetProperty("passedOver").EnumerateArray().Select(item => item.GetString()).ToArray();
        Check(offered.Length >= 21 && passedOver.Length >= 26, -1);
        for (var i = 0; i < offered.Length; i++) Check(OneTimeCode.Find(offered[i].Text) == offered[i].Code, i);
        Console.WriteLine($"PASS A one-time code is found beside a word that says so, as digits only ({offered.Length} samples)");
        for (var i = 0; i < passedOver.Length; i++) Check(OneTimeCode.Find(passedOver[i]) is null, i);
        Console.WriteLine($"PASS Phone numbers, amounts, times, dates, years, links and ties offer no code ({passedOver.Length} samples)");
        return Task.CompletedTask;
    }

    private static void Check(bool value, int sample)
    { if (!value) throw new Exception($"One-time code assertion failed on sample {sample}"); }
}
