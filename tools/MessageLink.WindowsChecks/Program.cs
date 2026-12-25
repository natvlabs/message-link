using MessageLink.WindowsPlatform;

// First, while nothing else has had a reason to load a graphics driver. "recordings" runs these alone, and
// "--without-recordings" leaves them out, as the harness does (SeparateProgramChecks).
if (args is not ["--without-recordings"]) await RecordingWaveformCheck.RunAsync();
if (args is ["recordings"]) return 0;

var protector = new WindowsStateProtector();
var plain = System.Text.Encoding.UTF8.GetBytes("synthetic private state");
var encrypted = await protector.ProtectAsync(plain);
var restored = await protector.UnprotectAsync(encrypted);
if (!plain.SequenceEqual(restored) || plain.SequenceEqual(encrypted)) throw new Exception("Windows user protection round-trip failed");
Console.WriteLine("PASS Windows user protection round-trip with synthetic data");
await ClipboardPhotoCheck.RunAsync();
await PhotoBackgroundCheck.RunAsync();
await NotificationStoreCheck.RunAsync();
NotificationTagCheck.Run();
ScheduledToastCheck.Run();
InstallHelpersCheck.Run();
return 0;
