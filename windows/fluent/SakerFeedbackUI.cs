using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool sakerFeedbackOpen, sakerFeedbackSending, sakerFeedbackCaptureActive;
    private ContentDialog? sakerFeedbackDialog;
    private CancellationTokenSource? sakerFeedbackCancellation;
    private bool FeedbackSending => sakerFeedbackSending;
    private bool FeedbackCaptureActive => sakerFeedbackCaptureActive;

    private async void ShowSakerFeedback()
    {
        if (closing || windowCloseRequested || sakerFeedbackOpen || appDialogActive || activeScriptRequest != null
            || FileExchangeOverlayActive || browserPrintDialogActive || windowsPrintActive || RootGrid.XamlRoot == null) return;
        if(!DeveloperFeedbackConfigured){
            var result=await ShowAppDialogAsync(new ContentDialog{Title="Feedback server not configured",Content="Feedback is optional. Before you can send a report, enter a private server's IP address in Settings, under Development environment use only.",PrimaryButtonText="Open settings",CloseButtonText="Close"});
            if(result==ContentDialogResult.Primary&&!closing)ShowSettings();
            return;
        }
        sakerFeedbackOpen = true;
        using var lifetime = new CancellationTokenSource();
        sakerFeedbackCancellation = lifetime;
        var cancellation = lifetime.Token;
        BrowserWindowImage? screenshot = null;
        Task? pendingSend = null;
        bool sent = false, captureRequested = false;
        bool Current() => !closing && !windowCloseRequested && !cancellation.IsCancellationRequested;

        var type = new ComboBox { Header = "Feedback type", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        type.Items.Add("Bug report"); type.Items.Add("Feature request"); type.SelectedIndex = 0;
        var title = new TextBox { Header = "Title", MaxLength = 160, PlaceholderText = "A short summary" };
        var description = new TextBox { Header = "Description", MaxLength = 65536, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 140, MaxHeight = 230,
            PlaceholderText = "What happened, what did you expect, or what would you like to add?" };
        var screenshotChoice = new CheckBox { Content = "Include a screenshot of this Saker window", IsChecked = false };
        var preview = new Image { MaxWidth = 570, MaxHeight = 240, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(preview, "Screenshot preview of this Saker window");
        var imageDetails = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var removeImage = new Button { Content = "Remove screenshot", HorizontalAlignment = HorizontalAlignment.Left };
        var previewPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        previewPanel.Children.Add(preview); previewPanel.Children.Add(imageDetails); previewPanel.Children.Add(removeImage);
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var progress = new ProgressRing { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(progress, "Sending feedback");
        var body = new StackPanel { Spacing = 12, MinWidth = 280, MaxWidth = 600 };
        body.Children.Add(type); body.Children.Add(title); body.Children.Add(description);
        body.Children.Add(new TextBlock { Text = "Saker sends only your message, its version, your Windows version, the processor type and a picture if you add one. Your browsing history and page addresses aren't added.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        body.Children.Add(screenshotChoice);
        body.Children.Add(new TextBlock { Text = "This form closes while the picture is taken, then comes back with a preview. The picture shows the page and the address bar, so close password manager and sign-in pages first. Check the preview for anything private before you send it.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        body.Children.Add(previewPanel); body.Children.Add(notice); body.Children.Add(progress);
        body.Children.Add(new TextBlock { Text = "Send to: " + ServerEndpointDisplay, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .75 });
        var scroller = new ScrollViewer { Content = body, MaxHeight = 650, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var dialog = new ContentDialog { Title = "Send feedback to Saker", Content = scroller, XamlRoot = RootGrid.XamlRoot,
            PrimaryButtonText = "Send feedback", SecondaryButtonText = "Capture screenshot", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false };

        void Message(string text)
        {
            notice.Text = text.Length > 700 ? text[..700] : text;
            notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
        bool ValidDraft() => !string.IsNullOrWhiteSpace(title.Text) && !string.IsNullOrWhiteSpace(description.Text)
            && title.Text.Length <= 160 && Encoding.UTF8.GetByteCount(description.Text) <= 64 * 1024;
        void Refresh()
        {
            var busy = sakerFeedbackSending || sakerFeedbackCaptureActive;
            dialog.IsPrimaryButtonEnabled = !busy && ValidDraft() && (screenshotChoice.IsChecked != true || screenshot != null);
            dialog.IsSecondaryButtonEnabled = !busy && type.SelectedIndex == 0 && screenshotChoice.IsChecked == true;
            dialog.SecondaryButtonText = screenshot == null ? "Capture screenshot" : "Recapture screenshot";
            type.IsEnabled = title.IsEnabled = description.IsEnabled = screenshotChoice.IsEnabled = removeImage.IsEnabled = !busy;
            screenshotChoice.IsEnabled = !busy && type.SelectedIndex == 0;
            progress.IsActive = sakerFeedbackSending;
            progress.Visibility = sakerFeedbackSending ? Visibility.Visible : Visibility.Collapsed;
        }
        void RemoveScreenshot()
        {
            preview.Source = null; previewPanel.Visibility = Visibility.Collapsed;
            screenshot?.Dispose(); screenshot = null; Refresh();
        }
        async Task SendAsync()
        {
            if (!Current() || sakerFeedbackSending || !ValidDraft() || screenshotChoice.IsChecked == true && screenshot == null) return;
            sakerFeedbackSending = true; Refresh(); Message("Sending feedback…");
            try {
                var submission = new FeedbackSubmission(type.SelectedIndex == 1 ? FeedbackKind.FeatureRequest : FeedbackKind.Bug,
                    title.Text.Trim(), description.Text, SakerBrand.DisplayVersion, RuntimeInformation.OSDescription,
                    RuntimeInformation.ProcessArchitecture.ToString(), screenshotChoice.IsChecked == true ? screenshot?.Png : null);
                var result = await SendSakerFeedbackAsync(submission, cancellation);
                if (!Current()) return;
                if (result.Success) { sent = true; StatusText.Text = "Feedback sent. Thank you."; dialog.Hide(); }
                else Message(string.IsNullOrWhiteSpace(result.Message) ? "Feedback could not be sent. Your draft is still here; try again." : result.Message);
            } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) {
                Log.Write("Saker feedback send: " + error.GetType().Name);
                if (Current()) Message("Feedback could not be sent. Your draft is still here; try again.");
            } finally { sakerFeedbackSending = false; if (Current()) Refresh(); }
        }
        dialog.PrimaryButtonClick += (_, args) => {
            args.Cancel = true;
            if (!sakerFeedbackSending) pendingSend = SendAsync();
        };
        dialog.SecondaryButtonClick += (_, args) => {
            if (sakerFeedbackSending || screenshotChoice.IsChecked != true) { args.Cancel = true; return; }
            if (SelectedTab is { IsExtensionHost: true }) {
                args.Cancel = true; Message("Switch to an ordinary web page first. Extension and password manager pages can't be captured."); return;
            }
            captureRequested = true;
        };
        dialog.CloseButtonClick += (_, _) => lifetime.Cancel();
        title.TextChanged += (_, _) => Refresh();
        description.TextChanged += (_, _) => {
            if (Encoding.UTF8.GetByteCount(description.Text) > 64 * 1024) Message("Please shorten the description to 64 KiB of text.");
            Refresh();
        };
        screenshotChoice.Checked += (_, _) => Refresh();
        screenshotChoice.Unchecked += (_, _) => RemoveScreenshot();
        removeImage.Click += (_, _) => screenshotChoice.IsChecked = false;
        type.SelectionChanged += (_, _) => {
            if (type.SelectedIndex != 0) { screenshotChoice.IsChecked = false; RemoveScreenshot(); }
            Refresh();
        };

        // Keep the existing app-dialog lock for the complete draft lifetime,
        // including capture/network gaps. No website or permission prompt may
        // replace it while the feedback ContentDialog is temporarily hidden.
        appDialogActive = true; appDialogAllowsExtensionTabCreationWait = false;
        RootGrid.PreviewKeyDown += SuppressFeedbackCaptureKeys;
        try {
            Refresh();
            while (Current() && !sent) {
                captureRequested = false; appDialog = sakerFeedbackDialog = dialog; UpdateOverlaySuppression();
                await dialog.ShowAsync();
                appDialog = null;
                if (!Current() || sent || !captureRequested) break;
                var selection = selectionGeneration;
                var capturedTab = SelectedTab;
                var document = capturedTab?.DocumentGeneration;
                var oldHitTesting = RootGrid.IsHitTestVisible;
                BrowserWindowImage? image = null;
                IDisposable? presentationLease = null;
                try {
                    sakerFeedbackCaptureActive = true; RootGrid.IsHitTestVisible = false;
                    bool nativePageVisible=capturedTab is {Closed:false,Error:"",IsExtensionHost:false} && !startPageVisible && !ResourceDiscardPlaceholderVisible;
                    if(nativePageVisible)
                        presentationLease=(host ?? throw new InvalidOperationException("The page is unavailable.")).BeginBrowserCapturePresentation(capturedTab!);
                    host?.DismissExtensionActionPopups(); UpdateOverlaySuppression();
                    // Drain modal removal/child restoration before the final GPU
                    // repaint; never send GDI paint or another XAML wait after it.
                    await WaitForFeedbackCompositionAsync(cancellation);
                    if(nativePageVisible)
                        await host!.PrepareBrowserCaptureAsync(capturedTab!, cancellation);
                    if (!Current() || capturedTab != SelectedTab || selection != selectionGeneration || document != capturedTab?.DocumentGeneration
                        || SelectedTab is { IsExtensionHost: true }) throw new OperationCanceledException(cancellation);
                    image = await BrowserWindowScreenshot.CaptureAsync(this,nativePageVisible,cancellation);
                    if (!Current() || capturedTab != SelectedTab || selection != selectionGeneration || document != capturedTab?.DocumentGeneration) {
                        image.Dispose(); image = null; if (Current()) Message("The page changed during capture. Capture it again."); continue;
                    }
                    using var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream)) {
                        writer.WriteBytes(image.Png); await writer.StoreAsync(); writer.DetachStream();
                    }
                    stream.Seek(0);
                    var source = new BitmapImage { DecodePixelWidth = 640 };
                    await source.SetSourceAsync(stream);
                    if (!Current()) continue;
                    screenshot?.Dispose(); screenshot = image; image = null;
                    preview.Source = source; previewPanel.Visibility = Visibility.Visible;
                    imageDetails.Text = $"{screenshot.Width} × {screenshot.Height} · {(screenshot.Png.Length + 1023) / 1024} KiB PNG";
                    Message("Check this picture of the whole window before you send it. Remove it if it shows anything private.");
                } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                catch (OperationCanceledException) { Message("The page changed during capture. Capture it again."); }
                catch (Exception error) {
                    string? reason=error is InvalidOperationException && error.Message is
                        "Keep this Saker window in front while capturing." or
                        "Move other windows away from Saker before capturing." or
                        "Don't move or cover Saker while the picture is taken." or
                        "Keep Saker fully on screen before capturing." or
                        "The window was covered or hidden while the picture was taken." or
                        "Resize the browser before capturing it." or
                        "Restore this Saker window before capturing it."
                        ?error.Message:null;
                    // Only these fixed product preconditions enter diagnostics;
                    // arbitrary native/encoder messages cannot include user data.
                    Log.Write("Saker feedback capture: " + error.GetType().Name+(reason==null?"":" "+reason));
                    Message((reason??"The screenshot could not be captured.")+" Try again, or uncheck the screenshot option to send without it.");
                } finally {
                    image?.Dispose(); sakerFeedbackCaptureActive = false;
                    try { RootGrid.IsHitTestVisible = oldHitTesting; UpdateOverlaySuppression(); Refresh(); }
                    finally { presentationLease?.Dispose(); }
                }
            }
        } catch (Exception error) { Log.Write("Saker feedback dialog: " + error.GetType().Name); }
        finally {
            lifetime.Cancel();
            if (pendingSend != null) { try { await pendingSend; } catch { } }
            preview.Source = null; screenshot?.Dispose(); screenshot = null;
            title.Text = ""; description.Text = "";
            RootGrid.PreviewKeyDown -= SuppressFeedbackCaptureKeys;
            sakerFeedbackDialog = null; sakerFeedbackCancellation = null;
            sakerFeedbackSending = sakerFeedbackCaptureActive = sakerFeedbackOpen = false;
            appDialog = null; appDialogActive = false; appDialogAllowsExtensionTabCreationWait = false;
            UpdateOverlaySuppression();
            if (!closing) {
                QueueMaintenance(); PumpScriptDialogs(); if (SelectedTab is { } tab) QueueSelectedFocus(tab);
                DispatcherQueue.TryEnqueue(MaybeShowPasswordManagerOnboarding); DispatcherQueue.TryEnqueue(TryOpenPasswordManagerInstall);
                DrainDeferredExtensionTabCreations(); PumpDownloadApplications(); PumpWebsitePermissions();
            }
        }
    }

    private void SuppressFeedbackCaptureKeys(object sender, KeyRoutedEventArgs args)
    { if (FeedbackCaptureActive) args.Handled = true; }

    private static async Task WaitForFeedbackCompositionAsync(CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        void Rendered(object? sender, object args) { if (++frames >= 2) ready.TrySetResult(); }
        CompositionTarget.Rendering += Rendered;
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellation); }
        finally { CompositionTarget.Rendering -= Rendered; }
    }

    private void DisposeSakerFeedback()
    {
        sakerFeedbackCancellation?.Cancel();
        sakerFeedbackDialog?.Hide();
    }
}
