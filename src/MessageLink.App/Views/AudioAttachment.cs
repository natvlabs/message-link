using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// A recording that plays inside its message, such as a Google Voice voicemail. It is read when it comes on screen
// (PrepareAsync) for its waveform, except where its provider's recordings wait for Play. The protected media cache
// supplies it to an in-memory player, and the same bytes are decoded in memory for the waveform (RecordingWaveform). One
// recording plays at a time and no plaintext audio file is created.
public sealed class AudioAttachment : UserControl
{
    private const int DefaultBarCount = 48;
    // A wider player earns more bars: the bars cap at 3px inside star-sized columns, so stretching the same 48 across
    // a full card would scatter them.
    private readonly int barCount;
    private static WeakReference<AudioAttachment>? current;
    private readonly SaveOffer offer;
    private readonly Button toggle, speed, save;
    private bool saving;
    private const string PlayGlyph = "\uE768", PauseGlyph = "\uE769", SaveGlyph = "\uE896";
    private readonly FontIcon glyph = new() { Glyph = PlayGlyph, FontSize = 17 };
    private readonly ProgressRing busy = new() { IsActive = false, Width = 19, Height = 19, Visibility = Visibility.Collapsed };
    private readonly Slider position = new() { Minimum = 0, Maximum = 1, StepFrequency = 0.1, IsEnabled = false,
        IsThumbToolTipEnabled = false, Opacity = 0, VerticalAlignment = VerticalAlignment.Stretch, UseSystemFocusVisuals = false };
    private readonly TextBlock time = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid waveform = new() { Height = 34, ColumnSpacing = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border[] bars;
    private readonly double[] levels;
    private readonly Brush playedBrush, unplayedBrush;
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private MediaPlayer? player;
    // The player's source, ended with it: a MediaSource is not let go by disposing its player (as AnimatedAttachment ends both).
    private MediaSource? playing;
    private IRandomAccessStream? audio;
    private CancellationTokenSource? loading;
    private readonly OnScreenRead waveformRead = new();
    private bool updatingPosition;
    private int pulseStep;
    private readonly string label;
    private readonly double[] rates = [1, 1.5, 2];
    private int rateIndex;

    // message: the one it came in, none for a recording not sent yet. stretch: fill the width it is given instead of the
    // bubble-sized default, for the call and voicemail card.
    public AudioAttachment(MessageAttachment attachment, ChatMessage? message = null, bool stretch = false)
    {
        offer = new(attachment, App.Ports.Attachments.CanSave);
        barCount = stretch ? 96 : DefaultBarCount;
        bars = new Border[barCount];
        levels = Enumerable.Repeat(0.18, barCount).ToArray();
        if (stretch) HorizontalAlignment = HorizontalAlignment.Stretch;
        label = MessageLink.Presentation.Services.RecordingLabel.Describe(attachment.Name, attachment.IsVoiceNote);
        time.Text = attachment.DurationSeconds is > 0 and < 86400 ? Clock(TimeSpan.FromSeconds(attachment.DurationSeconds.Value)) : label;
        time.Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush");
        playedBrush = ThemeResources.Brush("SystemControlHighlightAccentBrush");
        unplayedBrush = ThemeResources.Brush("TextFillColorTertiaryBrush");

        for (var i = 0; i < barCount; i++)
        {
            waveform.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Border { MaxWidth = 3, Height = 6, CornerRadius = new CornerRadius(1.5), Background = unplayedBrush,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch, Opacity = 0.65 };
            Grid.SetColumn(bar, i);
            waveform.Children.Add(bar);
            bars[i] = bar;
        }
        position.ValueChanged += Position_ValueChanged;
        AutomationProperties.SetName(position, label + " position");
        var waveContent = new Grid();
        waveContent.Children.Add(waveform);
        waveContent.Children.Add(position);
        var waveHost = new Border { MinWidth = 110, Padding = new Thickness(2), CornerRadius = new CornerRadius(4), Child = waveContent };
        position.GotFocus += (_, _) => { waveHost.BorderBrush = playedBrush; waveHost.BorderThickness = new Thickness(2); waveHost.Padding = new Thickness(0); };
        position.LostFocus += (_, _) => { waveHost.BorderThickness = new Thickness(0); waveHost.Padding = new Thickness(2); };

        var detail = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        detail.Children.Add(waveHost);
        detail.Children.Add(time);

        var layout = new Grid { ColumnSpacing = 10, Padding = new Thickness(8), MinWidth = stretch ? 0 : 280, MaxWidth = stretch ? double.PositiveInfinity : 440 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var face = new Grid();
        face.Children.Add(glyph);
        face.Children.Add(busy);
        toggle = new Button { Content = face, Width = 44, Height = 44, Padding = new Thickness(0), CornerRadius = new CornerRadius(22), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, "Play " + label.ToLowerInvariant());
        ToolTipService.SetToolTip(toggle, "Play");
        toggle.Click += Toggle_Click;
        layout.Children.Add(toggle);
        Grid.SetColumn(detail, 1);
        layout.Children.Add(detail);

        speed = new Button { Content = "1×", MinWidth = 42, Height = 32, Padding = new Thickness(7, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        AutomationProperties.SetName(speed, "Playback speed, 1 times");
        ToolTipService.SetToolTip(speed, "Playback speed");
        speed.Click += Speed_Click;
        Grid.SetColumn(speed, 2);
        layout.Children.Add(speed);

        save = new Button { Content = new FontIcon { Glyph = SaveGlyph, FontSize = 14 }, Width = 32, Height = 32, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(save, "Save " + label.ToLowerInvariant());
        ToolTipService.SetToolTip(save, "Save");
        save.IsEnabled = offer.CanSave;
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            saving = true;
            try { await App.Ports.AttachmentsFor(XamlRoot).SaveAsync(offer.Attachment, message); }
            finally { saving = false; save.IsEnabled = offer.CanSave; }
        };
        Grid.SetColumn(save, 3);
        layout.Children.Add(save);
        Content = new Border { CornerRadius = new CornerRadius(8), Background = ThemeResources.Brush("CardBackgroundFillColorDefaultBrush"), Child = layout };
        pulse.Tick += (_, _) => { pulseStep++; if (player is { } active) ShowPosition(active.PlaybackSession); };
        Loaded += async (_, _) => await PrepareAsync();
        Unloaded += (_, _) => Release();
    }

    private async void Toggle_Click(object sender, RoutedEventArgs args)
    {
        if (player is { } existing)
        {
            if (existing.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) existing.Pause();
            else { PauseOthers(); existing.Play(); }
            return;
        }
        if (loading is not null) return;
        using var operation = new CancellationTokenSource();
        loading = operation;
        SetBusy(true);
        try
        {
            var bytes = await App.Ports.MediaReader.ReadImageAsync(offer.Attachment, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var stream = await StreamOf(bytes, operation.Token);
            if (operation.IsCancellationRequested)
            {
                stream.Dispose();
                operation.Token.ThrowIfCancellationRequested();
            }
            audio = stream;
            var source = playing = MediaSource.CreateFromStream(stream, MessageLink.Presentation.Services.RecordingFormat.MimeType(bytes, offer.Attachment.MimeType));
            var started = new MediaPlayer { Source = source, AudioCategory = MediaPlayerAudioCategory.Media };
            started.PlaybackSession.PlaybackStateChanged += (session, _) => DispatcherQueue.TryEnqueue(() => ShowState(session));
            started.PlaybackSession.PositionChanged += (session, _) => DispatcherQueue.TryEnqueue(() => ShowPosition(session));
            started.PlaybackSession.NaturalDurationChanged += (session, _) => DispatcherQueue.TryEnqueue(() => ShowPosition(session));
            // Only the player playing now: a failure from an earlier one, arriving after another started, must not stop it.
            started.MediaFailed += (failed, _) => DispatcherQueue.TryEnqueue(() => { if (player != failed) return; Release(); time.Text = "Can't play"; });
            started.MediaEnded += (ended, _) => DispatcherQueue.TryEnqueue(() => { if (player == ended) ended.PlaybackSession.Position = TimeSpan.Zero; });
            player = started;
            started.PlaybackSession.PlaybackRate = rates[rateIndex];
            PauseOthers();
            current = new(this);
            started.Play();
            _ = waveformRead.ReplaceAsync(token => DecodeWaveformAsync(bytes, token));
            loading = null;
            SetBusy(false);
        }
        // Released meanwhile (scrolled away): by now the row may be playing or preparing for another visit, which this one's end must not touch.
        catch (Exception) when (loading != operation) { }
        catch (OperationCanceledException) { Release(); }
        catch (Exception) { Release(); if (IsLoaded) time.Text = "Unavailable"; }
    }

    // Fetched and decoded when the message comes on screen, so the waveform and the length are there before anybody
    // presses anything — which is what a phone shows. It is the same moment a picture in the conversation fetches
    // itself, and a recording is smaller than most pictures; nothing is downloaded for a message nobody scrolls to.
    //
    // No player is created here, deliberately. Preparing must never be able to make a sound, so the thing that can is
    // left entirely to Play. A voicemail is prepared too, for its waveform before Play: one at a time, so scrolling the
    // Voicemail view asks Google for its recordings one after another, never in a burst. Google Voice marks a voicemail
    // read with a request of its own, never by fetching its audio. A recording from a provider that says its recordings
    // wait for Play (ProviderMedia) is still left alone: an Instagram voice message, where every download is a request
    // of the user's real account and the length Instagram gives already shows.
    private static readonly SemaphoreSlim voicemailFetches = new(1, 1);
    private Task PrepareAsync()
    {
        if (MessageLink.Presentation.Services.ProviderMedia.RecordingWaitsForPlay(offer.Attachment.Id) || player is not null || loading is not null) return Task.CompletedTask;
        // Where it fails, the flat waveform and the name remain; Play says anything there is to say.
        return waveformRead.StartAsync(async token =>
        {
            byte[] bytes;
            if (!offer.Attachment.IsVoiceNote) bytes = await App.Ports.MediaReader.ReadImageAsync(offer.Attachment, token);
            else
            {
                await voicemailFetches.WaitAsync(token);
                try { bytes = await App.Ports.MediaReader.ReadImageAsync(offer.Attachment, token); }
                finally { voicemailFetches.Release(); }
            }
            token.ThrowIfCancellationRequested();
            await DecodeWaveformAsync(bytes, token);
        });
    }

    private void Speed_Click(object sender, RoutedEventArgs args)

    {
        rateIndex = (rateIndex + 1) % rates.Length;
        var rate = rates[rateIndex];
        speed.Content = rate.ToString("0.#") + "×";
        AutomationProperties.SetName(speed, $"Playback speed, {rate:0.#} times");
        if (player is { } active) active.PlaybackSession.PlaybackRate = rate;
    }

    private async Task DecodeWaveformAsync(byte[] bytes, CancellationToken token)
    {
        // With no waveform (RecordingWaveform) the flat one and the name remain, and the recording plays all the same.
        if (await RecordingWaveform.ReadAsync(bytes, barCount, token) is not { } wave || token.IsCancellationRequested || !IsLoaded) return;
        Array.Copy(wave.Levels, levels, barCount);
        // The length, once it is known, replaces the name under the waveform, which is what a phone shows
        // there. Only while nothing is playing: the player writes position and duration into the same line.
        if (player is null) time.Text = Clock(wave.Length);
        UpdateWaveform(player?.PlaybackSession);
    }

    private static async Task<InMemoryRandomAccessStream> StreamOf(byte[] bytes, CancellationToken token)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            using var writer = new DataWriter(stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask(token);
            writer.DetachStream();
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    // The same recording refreshed in place, playing or not: a save takes it as it is now.
    public void UpdateAttachment(MessageAttachment updated)
    {
        if (offer.Update(updated) && !saving) save.IsEnabled = offer.CanSave;
    }

    private void PauseOthers()
    {
        if (current?.TryGetTarget(out var other) == true && other != this) other.player?.Pause();
        current = new(this);
    }

    private void SetBusy(bool on)
    {
        busy.IsActive = on;
        busy.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        glyph.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        toggle.IsEnabled = !on;
    }

    private void ShowState(MediaPlaybackSession session)
    {
        if (player?.PlaybackSession != session) return;
        var playing = session.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;
        glyph.Glyph = playing ? PauseGlyph : PlayGlyph;
        ToolTipService.SetToolTip(toggle, playing ? "Pause" : "Play");
        AutomationProperties.SetName(toggle, (playing ? "Pause " : "Play ") + label.ToLowerInvariant());
        if (playing) pulse.Start(); else pulse.Stop();
        UpdateWaveform(session);
    }

    private void ShowPosition(MediaPlaybackSession session)
    {
        if (player?.PlaybackSession != session) return;
        var length = session.NaturalDuration.TotalSeconds;
        if (length <= 0) return;
        updatingPosition = true;
        position.IsEnabled = true;
        position.Maximum = length;
        position.Value = Math.Min(length, session.Position.TotalSeconds);
        updatingPosition = false;
        time.Text = $"{Clock(session.Position)} / {Clock(session.NaturalDuration)}";
        UpdateWaveform(session);
    }

    private void UpdateWaveform(MediaPlaybackSession? session)
    {
        var length = session?.NaturalDuration.TotalSeconds ?? 0;
        var progress = length > 0 ? Math.Clamp(session!.Position.TotalSeconds / length, 0, 1) : 0;
        var active = Math.Min(barCount - 1, (int)(progress * barCount));
        var playing = session?.PlaybackState == MediaPlaybackState.Playing;
        for (var i = 0; i < bars.Length; i++)
        {
            var pulseScale = playing && i == active ? 1 + 0.12 * Math.Sin(pulseStep * Math.PI / 2) : 1;
            bars[i].Height = Math.Clamp(5 + levels[i] * 25, 5, 30) * pulseScale;
            bars[i].Background = i <= active && progress > 0 ? playedBrush : unplayedBrush;
            bars[i].Opacity = i == active && playing ? 1 : i <= active && progress > 0 ? 0.9 : 0.55;
        }
    }

    private void Position_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (updatingPosition || player is not { } active) return;
        active.PlaybackSession.Position = TimeSpan.FromSeconds(args.NewValue);
        ShowPosition(active.PlaybackSession);
    }

    private static string Clock(TimeSpan span) => span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");

    private void Release()
    {
        loading?.Cancel();
        loading = null;
        SetBusy(false);
        waveformRead.Stop();
        pulse.Stop();
        var stopped = player;
        player = null;
        if (stopped is not null) { stopped.Pause(); stopped.Source = null; stopped.Dispose(); }
        playing?.Dispose();
        playing = null;
        audio?.Dispose();
        audio = null;
        glyph.Glyph = PlayGlyph;
        position.IsEnabled = false;
        position.Value = 0;
        UpdateWaveform(null);
    }
}
