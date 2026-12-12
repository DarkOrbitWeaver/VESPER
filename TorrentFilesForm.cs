using MonoTorrent;
using Vesper.Engine;

namespace VESPER;

// Explicit selection state, with no framework data binding. Paint only the
// visible rows: metadata can contain up to 10,000 files.
internal sealed class TorrentFileList : Control
{
    private readonly IReadOnlyList<TorrentFileView> _files;
    private readonly bool[] _selected;
    private readonly VesperPalette _palette;
    private readonly VScrollBar _scroll = new() { Dock = DockStyle.Right };
    private int _focus = -1, _hover = -1;
    private int RowHeight => UiKit.Scale(this, 44);
    private int VisibleRows => Math.Max(1, (Height + RowHeight - 1) / RowHeight);
    internal event Action? SelectionChanged;
    internal int FileCount => _files.Count;
    internal int SelectedCount { get; private set; }
    internal long SelectedBytes { get; private set; }
    internal TorrentFileList(IReadOnlyList<TorrentFileView> files, VesperPalette palette)
    {
        _files = files; _palette = palette;
        _selected = files.Select(f => f.Priority != Priority.DoNotDownload).ToArray();
        BackColor = palette.Surface; ForeColor = palette.Text;
        TabStop = true; AccessibleName = "Torrent files";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Controls.Add(_scroll);
        _scroll.ValueChanged += (_, _) => { _hover = -1; Invalidate(); };
        Recount();
    }
    internal Dictionary<string, Priority> GetSelection() => _files.Select((f, i) =>
        (f.Path, Priority: !_selected[i] ? Priority.DoNotDownload : f.Priority == Priority.DoNotDownload ? Priority.Normal : f.Priority))
        .ToDictionary(f => f.Path, f => f.Priority);
    internal void SelectAll(bool selected)
    {
        Array.Fill(_selected, selected); Recount(); Invalidate(); SelectionChanged?.Invoke();
    }
    internal void ToggleRow(int i)
    {
        if ((uint)i >= (uint)_files.Count) return;
        _selected[i] = !_selected[i];
        SelectedCount += _selected[i] ? 1 : -1;
        SelectedBytes += _selected[i] ? _files[i].Length : -_files[i].Length;
        Invalidate(); SelectionChanged?.Invoke();
    }
    private void Recount()
    {
        SelectedCount = 0; SelectedBytes = 0;
        for (int i = 0; i < _files.Count; i++)
            if (_selected[i]) { SelectedCount++; SelectedBytes += _files[i].Length; }
    }
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_scroll is null || _files is null) return;
        _scroll.Minimum = 0; _scroll.Maximum = Math.Max(0, _files.Count - 1);
        _scroll.LargeChange = Math.Max(1, Height / RowHeight);
        _scroll.SmallChange = 1; _scroll.Visible = _files.Count > _scroll.LargeChange;
        SetScroll(_scroll.Value);
    }
    private void SetScroll(int value) => _scroll.Value = Math.Clamp(value, 0, Math.Max(0, _scroll.Maximum - _scroll.LargeChange + 1));
    private int Hit(Point point) => point.X >= 0 && point.X < Width - (_scroll.Visible ? _scroll.Width : 0)
        && point.Y >= 0 && point.Y < Height && _scroll.Value + point.Y / RowHeight < _files.Count ? _scroll.Value + point.Y / RowHeight : -1;
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e); int row = Hit(e.Location);
        if (_hover != row) { _hover = row; Cursor = row >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = -1; Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); SetScroll(_scroll.Value - Math.Sign(e.Delta) * 3); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || e.Clicks != 1) return;
        int i = Hit(e.Location); if (i < 0) return;
        Focus(); _focus = i; ToggleRow(i);
    }
    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
        || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_files.Count == 0) return;
        if (e.KeyCode == Keys.Space) { if (_focus < 0) _focus = 0; ToggleRow(_focus); }
        else if (e.Control && e.KeyCode == Keys.A) SelectAll(true);
        else
        {
            int next = e.KeyCode switch { Keys.Up => _focus - 1, Keys.Down => _focus + 1, Keys.Home => 0, Keys.End => _files.Count - 1,
                Keys.PageUp => _focus - VisibleRows, Keys.PageDown => _focus + VisibleRows, _ => -2 };
            if (e.KeyCode is not (Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)) return;
            _focus = Math.Clamp(next, 0, _files.Count - 1);
            if (_focus < _scroll.Value) SetScroll(_focus);
            else if (_focus >= _scroll.Value + _scroll.LargeChange) SetScroll(_focus - _scroll.LargeChange + 1);
            Invalidate();
        }
        e.Handled = true; e.SuppressKeyPress = true;
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); if (_focus < 0) _focus = 0; Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int width = Math.Max(1, Width - (_scroll.Visible ? _scroll.Width : 0));
        int p = UiKit.Scale(this, 10), mark = UiKit.Scale(this, 15), glyph = UiKit.Scale(this, 20);
        int sizeWidth = UiKit.Scale(this, 104);
        using var divider = new Pen(_palette.Border);
        using var small = new Font(Font.FontFamily, Math.Max(7, Font.Size - 1), FontStyle.Regular);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | VesperDrawing.PaintTextFlags;
        for (int i = _scroll.Value; i < Math.Min(_files.Count, _scroll.Value + VisibleRows); i++)
        {
            var row = new Rectangle(0, (i - _scroll.Value) * RowHeight, width, RowHeight);
            var file = _files[i]; bool selected = _selected[i];
            using (var fill = new SolidBrush(i == _hover ? _palette.Selection : _palette.Surface)) e.Graphics.FillRectangle(fill, row);
            int center = row.Top + row.Height / 2;
            VesperDrawing.CheckBox(e.Graphics, new Rectangle(p, center - mark / 2, mark, mark), _palette, selected, Enabled);
            int iconX = p * 2 + mark;
            VesperDrawing.Icon(e.Graphics, TorrentFileGlyph(file.Path), new Rectangle(iconX, center - glyph / 2, glyph, glyph),
                selected ? _palette.MutedGreen : _palette.Muted);
            int left = iconX + glyph + p, right = Math.Max(left + 1, width - sizeWidth - p);
            var ink = selected ? _palette.Text : _palette.Muted;
            string name = Path.GetFileName(file.Path), folder = Path.GetDirectoryName(file.Path) ?? "";
            var title = new Rectangle(left, row.Top, right - left, folder.Length == 0 ? row.Height : row.Height / 2 + UiKit.Scale(this, 3));
            TextRenderer.DrawText(e.Graphics, name, Font, title, ink, flags);
            if (folder.Length > 0)
                TextRenderer.DrawText(e.Graphics, folder, small, new Rectangle(left, title.Bottom - 2, right - left, row.Bottom - title.Bottom + 2), _palette.Muted, flags);
            TextRenderer.DrawText(e.Graphics, Formatting.Bytes(file.Length), Font,
                new Rectangle(right, row.Top, Math.Max(1, width - p - right), row.Height), ink, flags | TextFormatFlags.Right);
            e.Graphics.DrawLine(divider, p, row.Bottom - 1, width - p, row.Bottom - 1);
            if (Focused && ShowFocusCues && i == _focus) VesperDrawing.FocusOutline(e.Graphics, Rectangle.Inflate(row, -2, -2), _palette.Text);
        }
    }
    private static VesperIcon TorrentFileGlyph(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".mkv" or ".webm" or ".avi" => VesperIcon.Video,
        ".mp3" or ".m4a" or ".flac" or ".wav" => VesperIcon.Audio,
        ".zip" or ".rar" or ".7z" => VesperIcon.Archive,
        ".pdf" or ".txt" or ".md" => VesperIcon.Document,
        _ => VesperIcon.File
    };
}

internal sealed class TorrentFilesForm : VesperPopupForm
{
    private readonly TorrentFileList _files;
    private readonly TextBox _folder = new();
    private readonly VesperCheckBox _seed, _all;
    private readonly Label _summary = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly VesperButton _accept = new() { Text = "Download", Symbol = VesperIcon.Download, Primary = true };
    private bool _syncing;
    internal Dictionary<string, Priority> Selection { get; private set; } = [];
    internal string Destination => _folder.Text.Trim();
    internal bool Seed => _seed.Checked;
    internal TorrentFileList FileList => _files;

    internal TorrentFilesForm(string title, IReadOnlyList<TorrentFileView> files, string folder, VesperPreferences prefs, bool existing = false, bool seed = false)
    {
        var colors = UiKit.Palette(prefs);
        Text = title; AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(780, 520); MinimumSize = new Size(600, 400);
        Font = new Font("Segoe UI", 9); BackColor = colors.Surface; ForeColor = colors.Text;
        StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
        VesperWindowChrome.Brand(this);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 12, 20, 12), ColumnCount = 1, RowCount = 7, BackColor = colors.Surface };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int h in new[] { 30, 24, 34 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (int h in new[] { 48, 32, 48 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        var headingFont = new Font(Font.FontFamily, 12, FontStyle.Bold);
        Disposed += (_, _) => headingFont.Dispose();
        layout.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill, AutoEllipsis = true, Font = headingFont, ForeColor = colors.Text }, 0, 0);
        layout.Controls.Add(new Label { Text = existing ? "Choose which files to keep downloading." : "Choose the files you want to download.", Dock = DockStyle.Fill, ForeColor = colors.Muted }, 0, 1);
        var header = new Panel { Dock = DockStyle.Fill, BackColor = colors.Secondary };
        _all = new VesperCheckBox(colors) { Text = "Select all files", Dock = DockStyle.Left, Width = 180, Padding = new Padding(8, 0, 0, 0) };
        header.Controls.Add(new Label { Text = "Size", Dock = DockStyle.Right, Width = 118, ForeColor = colors.Muted, TextAlign = ContentAlignment.MiddleRight, Padding = new Padding(0, 0, 12, 0) });
        header.Controls.Add(_all); layout.Controls.Add(header, 0, 2);
        _files = new TorrentFileList(files, colors) { Dock = DockStyle.Fill, Margin = Padding.Empty };
        layout.Controls.Add(_files, 0, 3);
        _all.CheckedChanged += (_, _) => { if (!_syncing) _files.SelectAll(_all.Checked); };
        _files.SelectionChanged += RefreshSummary;
        var dest = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 0, 0, 0) };
        dest.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72)); dest.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); dest.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        dest.Controls.Add(new Label { Text = "Save in", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = colors.Muted }, 0, 0);
        _folder.Text = folder; _folder.Dock = DockStyle.Fill; _folder.ReadOnly = existing;
        _folder.BackColor = colors.Secondary; _folder.ForeColor = colors.Text; _folder.BorderStyle = BorderStyle.FixedSingle;
        dest.Controls.Add(_folder, 1, 0);
        var browse = new VesperButton { Text = "Browse", Dock = DockStyle.Fill, Enabled = !existing }; browse.ApplyPalette(colors);
        browse.Click += (_, _) => { using var picker = new FolderBrowserDialog { SelectedPath = _folder.Text }; if (picker.ShowDialog(this) == DialogResult.OK) _folder.Text = picker.SelectedPath; };
        dest.Controls.Add(browse, 2, 0); layout.Controls.Add(dest, 0, 4);
        _seed = new VesperCheckBox(colors) { Text = "Keep seeding after completion", Dock = DockStyle.Left, Width = 260, Checked = seed };
        layout.Controls.Add(_seed, 0, 5);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 122));
        _summary.ForeColor = colors.Muted; footer.Controls.Add(_summary, 0, 0);
        var cancel = new VesperButton { Text = "Cancel", DialogResult = DialogResult.Cancel, Dock = DockStyle.Fill }; cancel.ApplyPalette(colors);
        _accept.Text = existing ? "Apply" : "Download"; _accept.Dock = DockStyle.Fill; _accept.ApplyPalette(colors);
        _accept.Click += (_, _) =>
        {
            if (_files.SelectedCount == 0) return;
            if (!PathSafety.TryGetFullPath(Destination, out _, out string error))
            { VesperMessageBox.Show(this, error, "Invalid destination", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            Selection = _files.GetSelection(); DialogResult = DialogResult.OK; Close();
        };
        footer.Controls.Add(cancel, 1, 0); footer.Controls.Add(_accept, 2, 0); layout.Controls.Add(footer, 0, 6);
        Controls.Add(layout); CancelButton = cancel; AcceptButton = _accept;
        RefreshSummary(); VesperDialogChrome.Attach(this, "Torrent files", colors, VesperIcon.Download);
    }
    private void RefreshSummary()
    {
        _syncing = true;
        try { _all.Checked = _files.SelectedCount == _files.FileCount; }
        finally { _syncing = false; }
        _summary.Text = $"{_files.SelectedCount} of {_files.FileCount} files · {Formatting.Bytes(_files.SelectedBytes)}";
        _accept.Enabled = _files.SelectedCount > 0;
    }
}
