using Avalonia.Automation;
using Avalonia.Controls;
using Vesper.Engine;
using static VESPER.Dialogs;

namespace VESPER;

internal sealed class RescueDialog : VesperDialog
{
    internal RescueDialog(DownloadEngine engine, JobSnapshot job)
        : base("Replace download link", 520, 430, Glyph.Link, DownloadActionEligibility.IsRefreshOnly(job)
            ? "VESPER  /  Refresh original media link" : "VESPER  /  Replace link")
    {
        Height = double.NaN;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 570;
        var lifetime = new CancellationTokenSource();
        CancellationToken ct = lifetime.Token;
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        };

        bool refreshOnly = DownloadActionEligibility.IsRefreshOnly(job);
        string? pieceMapJson = null;
        bool advancedVisible = false;
        var status = Text("", true);
        var separate = Button("Queue a separate download", () => { });
        separate.IsVisible = false;

        var fileName = Text(job.FileName);
        fileName.FontSize = 14;
        fileName.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        Body.Children.Add(fileName);
        string saved = job.CommittedBytes > 0
            ? $"{Formatting.Bytes(job.CommittedBytes)} saved{(job.TotalBytes is long total ? $" of {Formatting.Bytes(total)}" : "")}."
            : "Nothing has been saved yet.";
        Body.Children.Add(Text(saved + " VESPER checks a replacement before reusing saved data.", true));

        var link = new TextBox { Watermark = "New direct download URL", MinHeight = 38 };
        AutomationProperties.SetName(link, "Replacement download URL");
        var advanced = Button("Advanced verification (optional)", () => { });
        var sha = new TextBox { Watermark = "Publisher-provided SHA-256", IsVisible = false };
        AutomationProperties.SetName(sha, "Trusted SHA-256 checksum");
        var pieceMapButton = Button("Load trusted piece map…", () => { });
        pieceMapButton.IsVisible = false;
        var pieceMapLabel = Text("Only use a piece map from a source you trust.", true);
        pieceMapLabel.IsVisible = false;

        if (!refreshOnly)
        {
            Body.Children.Add(Text("New download link", true));
            Body.Children.Add(link);
            Body.Children.Add(advanced);
            Body.Children.Add(sha);
            Body.Children.Add(Row(pieceMapButton, pieceMapLabel));
            Body.Children.Add(Text("A page or server response is not trusted just because it provides a hash. Only enter a checksum you can verify independently.", true));
            Body.Children.Add(separate);
        }
        else
        {
            Body.Children.Add(Text("This media download can be refreshed from its original page. VESPER will check the new source before accepting it.", true));
        }
        Body.Children.Add(status);

        var operationButtons = new List<Button>();
        if (MediaSourceRescue.CanRefresh(job))
            operationButtons.Add(Button("Refresh original source", () => _ = TryAsync(async () =>
            {
                RescueResult result = await MediaSourceRescue.RefreshAsync(engine, job,
                    EngineHost.MediaNetwork(options: engine.Options), ct);
                return result;
            })));
        if (!refreshOnly)
            operationButtons.Add(Button("Replace link", () => _ = TryReplaceAsync(), true));
        foreach (Button button in operationButtons) Footer.Children.Add(button);
        Footer.Children.Insert(0, CancelButton("Close"));

        void ToggleAdvanced()
        {
            advancedVisible = !advancedVisible;
            advanced.Content = advancedVisible ? "Hide advanced verification" : "Advanced verification (optional)";
            sha.IsVisible = pieceMapButton.IsVisible = pieceMapLabel.IsVisible = advancedVisible;
        }

        async Task LoadPieceMapAsync()
        {
            try
            {
                if (await OpenFile(this, "Choose trusted piece map", "*.json") is not { } path || ct.IsCancellationRequested) return;
                var info = new FileInfo(path);
                if (info.Length > 8 * 1024 * 1024) throw new IOException("That file is too large to be a piece map.");
                string json = await File.ReadAllTextAsync(path, ct);
                if (!PieceMap.TryParse(json, out PieceMap map, out string problem))
                {
                    status.Text = problem;
                    pieceMapJson = null;
                    pieceMapLabel.Text = "No trusted piece map loaded.";
                    return;
                }
                pieceMapJson = json;
                pieceMapLabel.Text = $"{Path.GetFileName(path)} · {map.PieceCount} pieces of {Formatting.Bytes(map.PieceLength)}";
                status.Text = "Piece map loaded. Verify its source before trusting it.";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                status.Text = "The piece map could not be loaded. " + ex.Message;
            }
        }

        async Task<bool> ReplaceAsync()
        {
            if (refreshOnly) return false;
            string replacement = link.Text?.Trim() ?? "";
            if (!UrlPolicy.TryParse(replacement, out Uri uri, out string problem))
            {
                status.Text = problem;
                link.Focus();
                return false;
            }
            if (MediaPageLinks.TryGetSite(uri, out string site))
            {
                status.Text = $"That is a {site} page, not a direct file link. Open it in the browser and use the VESPER media picker.";
                link.Focus();
                return false;
            }
            if (uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                status.Text = "Choose a direct file link. Use media discovery to select a format for a DASH manifest.";
                link.Focus();
                return false;
            }

            RescueResult result = await engine.ReplaceLinkAsync(job.Id, replacement,
                new RescueInput(sha.Text?.Trim(), pieceMapJson), ct);
            if (ct.IsCancellationRequested) return false;
            if (result.Accepted)
            {
                string message = result.RetainedBytes == 0
                    ? "Link updated. VESPER will check the file when it starts."
                    : result.Mode == RescueMode.R1
                        ? "New link saved. Existing data will be checked against the trusted checksum before the file is finished."
                        : "Link updated. Saved progress was kept where it could be safely reused.";
                if (result.PiecesToRefetch > 0) message += $" {result.PiecesToRefetch} missing or damaged parts will be fetched.";
                status.Text = message;
                separate.IsVisible = false;
                advanced.IsEnabled = false;
                link.IsEnabled = sha.IsEnabled = pieceMapButton.IsEnabled = false;
                foreach (Button button in operationButtons) button.IsVisible = false;
                return true;
            }
            status.Text = result.StateAfterAttempt == JobState.Paused
                ? "The download is paused. " + result.Message
                : result.StateAfterAttempt is JobState state && JobStates.IsActive(state)
                    ? "The download is still active. " + result.Message
                    : result.Message;
            separate.IsVisible = true;
            return false;
        }

        async Task TryAsync(Func<Task<RescueResult>> operation)
        {
            SetBusy(true);
            status.Text = "Checking the replacement…";
            bool accepted = false;
            try
            {
                RescueResult result = await operation();
                if (ct.IsCancellationRequested) return;
                accepted = result.Accepted;
                status.Text = result.Message;
                if (result.Accepted)
                {
                    separate.IsVisible = false;
                    link.IsEnabled = sha.IsEnabled = pieceMapButton.IsEnabled = advanced.IsEnabled = false;
                    foreach (Button button in operationButtons) button.IsVisible = false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ct.IsCancellationRequested) status.Text = "The source could not be refreshed. No replacement was accepted. " + ex.Message;
            }
            finally { if (!accepted && !ct.IsCancellationRequested) SetBusy(false); }
        }

        async Task TryReplaceAsync()
        {
            SetBusy(true);
            status.Text = "Checking the replacement…";
            bool accepted = false;
            try { accepted = await ReplaceAsync(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ct.IsCancellationRequested) status.Text = "Could not replace the link. " + ex.Message;
            }
            finally { if (!accepted && !ct.IsCancellationRequested) SetBusy(false); }
        }

        void QueueSeparate()
        {
            if (!UrlPolicy.TryParse(link.Text?.Trim(), out Uri uri, out string problem))
            {
                status.Text = problem;
                return;
            }
            if (MediaPageLinks.TryGetSite(uri, out _)
                || uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                status.Text = "Choose a direct file link for a separate download.";
                return;
            }
            try
            {
                AddResult added = engine.Add(new AddRequest(link.Text?.Trim() ?? "", job.Destination, StartNow: false));
                if (!added.Ok)
                {
                    status.Text = added.Message;
                    return;
                }
                status.Text = "A separate download was queued. The original partial file was left as it was.";
                separate.IsVisible = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or NotSupportedException)
            {
                status.Text = "The separate download could not be queued. " + ex.Message;
            }
        }

        void SetBusy(bool busy)
        {
            advanced.IsEnabled = link.IsEnabled = sha.IsEnabled = pieceMapButton.IsEnabled = !busy;
            foreach (Button button in operationButtons) button.IsEnabled = !busy;
            separate.IsEnabled = !busy;
        }

        advanced.Click += (_, _) => ToggleAdvanced();
        pieceMapButton.Click += async (_, _) =>
        {
            pieceMapButton.IsEnabled = false;
            try { await LoadPieceMapAsync(); }
            finally { pieceMapButton.IsEnabled = !ct.IsCancellationRequested; }
        };
        separate.Click += (_, _) => QueueSeparate();
    }
}
