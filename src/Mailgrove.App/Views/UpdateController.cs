using Mailgrove.App.Helpers;
using Mailgrove.Updates;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Mailgrove.App.Views;

public enum UpdateCheckOutcome { UpToDate, Offered, Failed, NotInstalled }

/// <summary>
/// The update experience: a check at start and every 6 hours, the dialog with the release notes, the download with progress, and the
/// hand-over to Velopack. Velopack only does the mechanics; the choices ("Remind me later", "Skip this version") live in
/// <see cref="UpdatePolicy"/> and are stored in updates.json.
/// </summary>
public sealed class UpdateController : IDisposable
{
    private readonly IUpdateClient _client;
    private readonly UpdatePreferencesStore _store;
    private readonly Func<MainWindow?> _window;
    private readonly Func<DateTimeOffset> _now;
    private Timer? _timer;
    private int _busy;
    private UpdateOffer? _waiting;     // found while the window was hidden; shown when it comes back

    public UpdateController(IUpdateClient client, UpdatePreferencesStore store, Func<MainWindow?> window, Func<DateTimeOffset>? now = null)
    {
        _client = client; _store = store; _window = window; _now = now ?? (() => DateTimeOffset.Now);
    }

    public bool IsInstalled => _client.IsInstalled;
    public UpdatePreferences Preferences => _store.Load();
    public string? LastError { get; private set; }

    public void SetAutoCheck(bool on) => _store.Update(p => p with { AutoCheck = on });
    public void SetAutoInstall(bool on) => _store.Update(p => p with { AutoInstall = on });

    /// <summary>Starts the timer (first check shortly after start, then every 6 hours) and shows what an earlier silent update left to say.</summary>
    public void Start()
    {
        if (!_client.IsInstalled) return;
        _timer = new Timer(_ => _ = AutomaticCheckAsync(), null, TimeSpan.FromSeconds(20), UpdatePolicy.CheckInterval);
        if (_window() is { } w) w.Activated += OnWindowActivated;
    }

    /// <summary>
    /// Early in <c>Program.Main</c>: a silently downloaded update is installed at the next start, unless an archive run is active.
    /// Returns true when the process is about to be replaced (the caller ends at once).
    /// </summary>
    public static bool TryInstallPendingAtStart(IUpdateClient client, UpdatePreferencesStore store)
    {
        try
        {
            if (!client.IsInstalled || client.PendingVersion is null || !store.Load().AutoInstall || RunGuard.IsRunActive()) return false;
            store.Update(p => p with { SilentlyInstalledFrom = client.CurrentVersion });
            client.ApplyPendingNowAndRestart();
            return true;
        }
        catch (Exception ex) { CrashLog.Write("Installing the pending update failed: " + ex.Message); return false; }
    }

    /// <summary>Text for the outcomes that show no update dialog ("Mailgrove is up to date", the failure, the not-installed note).</summary>
    public string? DescribeOutcome(UpdateCheckOutcome outcome) => outcome switch
    {
        UpdateCheckOutcome.UpToDate => L10n.Get("Update.UpToDate"),
        UpdateCheckOutcome.Failed => L10n.Format("Update.CheckFailed", LastError ?? ""),
        UpdateCheckOutcome.NotInstalled => L10n.Get("Update.NotInstalled"),
        _ => null,
    };

    /// <summary>Tray menu "Check for updates…": brings the window forward and answers with the dialog or a short message.</summary>
    public async Task CheckFromTrayAsync()
    {
        var window = _window();
        if (window is null) return;
        window.ShowAndActivate();
        var outcome = await CheckAsync(manual: true);
        if (DescribeOutcome(outcome) is { } text && window.Content?.XamlRoot is { } root)
            await DialogLayout.Apply(new ContentDialog { XamlRoot = root, Title = "Mailgrove", Content = text, CloseButtonText = L10n.Get("Common.Ok") }).ShowAsync();
    }

    private async Task AutomaticCheckAsync()
    {
        if (!_store.Load().AutoCheck) return;
        await CheckAsync(manual: false);
    }

    /// <summary>"Check for updates": shows the dialog when there is one. The outcome tells the caller what to say otherwise.</summary>
    public async Task<UpdateCheckOutcome> CheckAsync(bool manual)
    {
        if (!_client.IsInstalled) return UpdateCheckOutcome.NotInstalled;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return UpdateCheckOutcome.UpToDate;
        try
        {
            LastError = null;
            var offer = await _client.CheckAsync(CancellationToken.None);
            if (offer is null) return UpdateCheckOutcome.UpToDate;
            var prefs = _store.Load();
            if (!UpdatePolicy.ShouldShow(offer, prefs, _now(), manual)) return UpdateCheckOutcome.Offered;
            if (prefs.AutoInstall && !manual && !offer.Critical) { await DownloadSilentlyAsync(offer); return UpdateCheckOutcome.Offered; }
            await ShowOfferAsync(offer);
            return UpdateCheckOutcome.Offered;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            CrashLog.Write("Update check failed: " + ex.Message);
            return UpdateCheckOutcome.Failed;
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private async Task DownloadSilentlyAsync(UpdateOffer offer)
    {
        if (_client.PendingVersion == offer.Version) return;
        await _client.DownloadAsync(offer, _ => { }, CancellationToken.None);
        // It installs at the next start (see TryInstallPendingAtStart).
    }

    /// <summary>--dialog update (only with --demo): the update dialog with example notes; nothing is looked up or downloaded.</summary>
    internal Task ShowDemoAsync() => App.StartArgs.ContainsKey("demo") && _window() is { } window
        ? RunDialogAsync(window, new UpdateOffer("1.3.0", "1.4.0", [new ReleaseNote("1.4.0", "### Search\n- Results open faster in large archives.\n- `has:attachment` also finds calendar files.\n\n### Import\n- The queue shows the time left for each file.")], false, new object()))
        : Task.CompletedTask;

    private Task ShowOfferAsync(UpdateOffer offer)
    {
        var tcs = new TaskCompletionSource();
        var window = _window();
        if (window is null) return Task.CompletedTask;
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!window.AppWindow.IsVisible) { _waiting = offer; return; }   // do not pop up over a window nobody sees
                await RunDialogAsync(window, offer);
            }
            catch (Exception ex) { CrashLog.Write("Update dialog failed: " + ex.Message); }
            finally { tcs.TrySetResult(); }
        });
        return tcs.Task;
    }

    private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        var window = _window();
        if (window is null) return;
        if (_waiting is { } offer && Interlocked.Exchange(ref _busy, 1) == 0)
        {
            _waiting = null;
            try { await RunDialogAsync(window, offer); }
            catch (Exception ex) { CrashLog.Write("Update dialog failed: " + ex.Message); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }
        else if (_store.Load().SilentlyInstalledFrom is { } from && from != _client.CurrentVersion)
        {
            _store.Update(p => p with { SilentlyInstalledFrom = null });
            await ShowInstalledNoticeAsync(window);
        }
    }

    // ------------------------------------------------------------------------------------------------------------ dialogs

    private async Task RunDialogAsync(MainWindow window, UpdateOffer offer)
    {
        if (window.Content?.XamlRoot is not { } root) return;
        using var cts = new CancellationTokenSource();
        var downloaded = false;

        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var dialog = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = root,
            PrimaryButtonText = L10n.Get("Update.Install"),
            SecondaryButtonText = L10n.Get("Update.Later"),
            CloseButtonText = offer.Critical ? "" : L10n.Get("Update.Skip"),   // a critical release cannot be skipped
            DefaultButton = ContentDialogButton.Primary,
            Content = BuildContent(offer, progress, status),
        });
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;   // the German button texts need more than the standard width
        if (offer.Critical) status.Text = L10n.Get("Update.Critical");
        if (offer.Critical) status.Visibility = Visibility.Visible;

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (!downloaded)
                {
                    args.Cancel = true;                       // stay open: download first, then offer "Install and relaunch"
                    dialog.IsPrimaryButtonEnabled = false;
                    progress.Visibility = Visibility.Visible;
                    status.Visibility = Visibility.Visible;
                    status.Text = L10n.Get("Update.Downloading");
                    try
                    {
                        await _client.DownloadAsync(offer, p => dialog.DispatcherQueue.TryEnqueue(() => progress.Value = p), cts.Token);
                        downloaded = true;
                        progress.Value = 100;
                        status.Text = L10n.Get("Update.Downloaded");
                        dialog.PrimaryButtonText = L10n.Get("Update.InstallRelaunch");
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        CrashLog.Write("Update download failed: " + ex.Message);
                        status.Text = L10n.Format("Update.DownloadFailed", ex.Message);
                        progress.Visibility = Visibility.Collapsed;
                    }
                    dialog.IsPrimaryButtonEnabled = true;
                    return;
                }
                // Downloaded: an archive run must not be cut off, so wait for the run lock.
                if (RunGuard.IsRunActive())
                {
                    args.Cancel = true;
                    dialog.IsPrimaryButtonEnabled = false;
                    status.Text = L10n.Get("Update.WaitingForRun");
                    while (RunGuard.IsRunActive() && !cts.IsCancellationRequested) await Task.Delay(TimeSpan.FromSeconds(3));
                    if (cts.IsCancellationRequested) return;
                    args.Cancel = false;
                }
            }
            finally { deferral.Complete(); }
        };
        dialog.Closing += (_, args) => { if (args.Result != ContentDialogResult.Primary || !downloaded) cts.Cancel(); };

        var result = await dialog.ShowAsync();
        switch (result)
        {
            case ContentDialogResult.Primary when downloaded:
                _client.ApplyAfterExit(offer, restart: true);
                window.ExitApp();
                break;
            case ContentDialogResult.Secondary:
                _store.Update(p => UpdatePolicy.Remind(p, _now()));
                break;
            case ContentDialogResult.None:
                _store.Update(p => UpdatePolicy.Skip(p, offer));      // "Skip this version" (for a critical release: nothing)
                break;
        }
    }

    private static UIElement BuildContent(UpdateOffer offer, ProgressBar progress, TextBlock status)
    {
        var icon = new Image { Width = 56, Height = 56, VerticalAlignment = VerticalAlignment.Top };
        var png = Path.Combine(AppContext.BaseDirectory, "Assets", "mailgrove-256.png");
        if (File.Exists(png)) icon.Source = new BitmapImage(new Uri(png));

        var heading = new StackPanel { Spacing = 4 };
        heading.Children.Add(new TextBlock { Text = L10n.Get("Update.Heading"), Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
        heading.Children.Add(new TextBlock
        {
            Text = L10n.Format("Update.Versions", offer.Version, offer.CurrentVersion),
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });

        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(heading, 1);
        header.Children.Add(icon);
        header.Children.Add(heading);

        var notes = new ScrollViewer
        {
            MaxHeight = 300, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(0, 0, 12, 0),
            Content = BuildNotes(offer.Notes),
        };

        var root = new StackPanel { MinWidth = 640, MaxWidth = 700 };
        root.Children.Add(header);
        root.Children.Add(new TextBlock { Text = L10n.Get("Update.NotesTitle"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) });
        root.Children.Add(notes);
        root.Children.Add(progress);
        root.Children.Add(status);
        return root;
    }

    /// <summary>The notes of every version in between as formatted text: headings, bullets, bold, italic, code and links.</summary>
    private static RichTextBlock BuildNotes(IReadOnlyList<ReleaseNote> notes)
    {
        var rich = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        foreach (var note in notes)
        {
            var title = new Paragraph { FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(0, 8, 0, 4) };
            title.Inlines.Add(new Run { Text = L10n.Format("Update.NotesVersion", note.Version) });
            rich.Blocks.Add(title);
            var blocks = ReleaseNotes.Parse(note.Markdown);
            if (blocks.Count == 0)
            {
                var none = new Paragraph();
                none.Inlines.Add(new Run { Text = L10n.Get("Update.NoNotes") });
                rich.Blocks.Add(none);
            }
            foreach (var block in blocks)
            {
                var p = new Paragraph { Margin = new Thickness(block.Kind == NoteBlockKind.Bullet ? 12 : 0, 2, 0, 2) };
                if (block.Kind == NoteBlockKind.Heading) { p.FontWeight = FontWeights.SemiBold; p.Margin = new Thickness(0, 8, 0, 2); }
                if (block.Kind == NoteBlockKind.Bullet) p.Inlines.Add(new Run { Text = "•  " });
                foreach (var span in block.Spans) p.Inlines.Add(ToInline(span));
                rich.Blocks.Add(p);
            }
        }
        return rich;
    }

    private static Inline ToInline(NoteSpan span)
    {
        if (span.Url is not null)
        {
            var link = new Hyperlink { NavigateUri = new Uri(span.Url) };
            link.Inlines.Add(new Run { Text = span.Text });
            return link;
        }
        var run = new Run { Text = span.Text };
        if (span.Bold) run.FontWeight = FontWeights.SemiBold;
        if (span.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
        if (span.Code) run.FontFamily = new FontFamily("Consolas");
        return run;
    }

    private async Task ShowInstalledNoticeAsync(MainWindow window)
    {
        if (window.Content?.XamlRoot is not { } root) return;
        var version = _client.CurrentVersion;
        var dialog = DialogLayout.Apply(new ContentDialog
        {
            XamlRoot = root,
            Title = L10n.Format("Update.InstalledTitle", version),
            Content = L10n.Get("Update.InstalledText"),
            PrimaryButtonText = L10n.Get("Update.ReleaseNotes"),
            CloseButtonText = L10n.Get("Common.Ok"),
        });
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"{VelopackUpdateClient.RepositoryUrl}/releases/tag/v{version}") { UseShellExecute = true }); }
            catch (Exception ex) { CrashLog.Write("Could not open the release notes: " + ex.Message); }
    }

    public void Dispose() => _timer?.Dispose();
}
