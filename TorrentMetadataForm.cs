using System.Diagnostics;

namespace VESPER;

// A branded preparation surface; cancellation hides it immediately while
// the service retains ownership of network cleanup.
internal sealed class TorrentMetadataForm : VesperPopupForm
{
    private readonly CancellationTokenSource _operation;
    private readonly Label _heading, _description, _elapsed;
    private readonly VesperButton _cancel;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly bool _magnet;
    private readonly Func<TorrentNetworkPolicy.DiscoveryProgress>? _discovery;
    private bool _finished;
    internal bool UserCancelled { get; private set; }

    internal TorrentMetadataForm(VesperPalette palette, bool magnet, CancellationTokenSource operation, Func<TorrentNetworkPolicy.DiscoveryProgress>? discovery = null)
    {
        _operation = operation;
        _magnet = magnet;
        _discovery = discovery;
        Text = "Preparing torrent";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(460, 278);
        BackColor = palette.Surface;
        ForeColor = palette.Text;
        StartPosition = FormStartPosition.Manual;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        var font = new Font("Segoe UI", 9F);
        var headingFont = new Font("Segoe UI", 12F, FontStyle.Bold);
        Font = font;
        Disposed += (_, _) => { font.Dispose(); headingFont.Dispose(); };
        VesperWindowChrome.Brand(this);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(22, 16, 22, 12),
            ColumnCount = 1, RowCount = 4, BackColor = palette.Surface
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        _heading = new Label
        {
            Dock = DockStyle.Fill, Text = "Finding files…",
            Font = headingFont, ForeColor = palette.Text, TextAlign = ContentAlignment.MiddleLeft
        };
        _description = new Label
        {
            Dock = DockStyle.Fill, ForeColor = palette.Muted,
            Text = magnet ? "Connecting to peers. You can choose your files before downloading." : "Retrieving the file list.",
            TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
        };
        _elapsed = new Label { Dock = DockStyle.Fill, ForeColor = palette.Muted, TextAlign = ContentAlignment.MiddleLeft };
        var actions = new Panel { Dock = DockStyle.Fill, BackColor = palette.Surface };
        _cancel = new VesperButton { Text = "Cancel", Symbol = VesperIcon.Close, Size = new Size(116, 33) };
        _cancel.ApplyPalette(palette);
        _cancel.Click += (_, _) => RequestCancel();
        actions.Controls.Add(_cancel);
        void PlaceCancel() => _cancel.SetBounds(Math.Max(0, actions.ClientSize.Width - UiKit.Scale(this, 116)),
            Math.Max(0, (actions.ClientSize.Height - UiKit.Scale(this, 33)) / 2), UiKit.Scale(this, 116),
            Math.Min(actions.ClientSize.Height, UiKit.Scale(this, 33)));
        actions.Resize += (_, _) => PlaceCancel();
        PlaceCancel();
        layout.Controls.Add(_heading, 0, 0);
        layout.Controls.Add(_description, 0, 1);
        var indicator = new Panel { Dock = DockStyle.Fill, BackColor = palette.Surface };
        _elapsed.Dock = DockStyle.Right; _elapsed.Width = 118; _elapsed.TextAlign = ContentAlignment.MiddleRight;
        indicator.Controls.Add(_elapsed);
        indicator.Paint += (_, e) =>
        {
            int width = Math.Max(0, indicator.ClientSize.Width - _elapsed.Width - 12);
            if (width < 16) return;
            int y = indicator.Height / 2 - 2;
            using var track = new SolidBrush(palette.Border);
            using var ink = new SolidBrush(palette.MutedGreen);
            e.Graphics.FillRectangle(track, 0, y, width, 4);
            int segment = Math.Max(8, width / 4);
            int x = (int)((Math.Sin(_clock.Elapsed.TotalSeconds * 1.8) + 1) * 0.5 * (width - segment));
            e.Graphics.FillRectangle(ink, x, y, segment, 4);
        };
        _timer.Tick += (_, _) => indicator.Invalidate();
        layout.Controls.Add(indicator, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        Controls.Add(layout);
        VesperDialogChrome.Attach(this, "Preparing torrent", palette, VesperIcon.Download);
        StartPosition = FormStartPosition.Manual;
        _timer.Tick += (_, _) => UpdateStatus();
        UpdateStatus();
        _timer.Start();
    }

    internal void CenterOn(Form owner)
    {
        Rectangle area = Screen.FromControl(owner).WorkingArea;
        Location = new Point(
            Math.Clamp(owner.Left + (owner.Width - Width) / 2, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(owner.Top + (owner.Height - Height) / 2, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    private void UpdateStatus()
    {
        if (_operation.IsCancellationRequested)
        {
            _heading.Text = "Stopping metadata lookup";
            _description.Text = "Releasing the metadata request. No download has been added.";
            _cancel.Enabled = false;
        }
        else if (_magnet && _discovery is not null && _clock.Elapsed >= TimeSpan.FromSeconds(2))
        {
            var progress = _discovery();
            if (_clock.Elapsed >= TimeSpan.FromSeconds(20))
                _description.Text = progress.Replies == 0 && progress.DhtReceived == 0
                    ? "Still connecting. Check your network or VPN settings." : "Still looking for the file list. Some peers take longer to respond.";
        }
        _elapsed.Text = $"Elapsed  {_clock.Elapsed:mm\\:ss}";
    }

    internal void RequestCancel()
    {
        if (_finished || UserCancelled) return;
        UserCancelled = true;
        _timer.Stop();
        Hide();
        if (!_operation.IsCancellationRequested) _operation.Cancel();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { RequestCancel(); return true; }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_finished) return;
        RequestCancel();
        // Hide immediately, but retain ownership until the service settles.
        if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
    }

    internal void Finish()
    {
        _finished = true;
        _timer.Stop();
        if (!IsDisposed) Hide();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _finished = true; _timer.Dispose(); }
        base.Dispose(disposing);
    }
}
