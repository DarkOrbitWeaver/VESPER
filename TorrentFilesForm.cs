using MonoTorrent;
using Vesper.Engine;

namespace VESPER;

// The same file-selection surface is used before adding a torrent and for
// adjusting an existing torrent. Priorities are per-file, not guessed by URL.
internal sealed class TorrentFilesForm : VesperPopupForm
{
    private readonly DataGridView _files = new();
    private readonly TextBox _folder = new();
    private readonly CheckBox _seed = new() { Text = "Keep seeding after completion", AutoSize = true };
    private readonly Label _summary = new() { AutoSize = true };
    private readonly VesperButton _accept = new() { Text = "Download", Symbol = VesperIcon.Download };
    internal Dictionary<string, Priority> Selection { get; private set; } = [];
    internal string Destination => _folder.Text.Trim();
    internal bool Seed => _seed.Checked;

    internal TorrentFilesForm(string title, IReadOnlyList<TorrentFileView> files, string folder, VesperPreferences prefs, bool existing = false, bool seed = false)
    {
        var colors = UiKit.Palette(prefs);
        Text = title;
        ClientSize = new Size(880, 560);
        MinimumSize = new Size(700, 450);
        Font = new Font("Segoe UI", 9);
        BackColor = colors.Surface; ForeColor = colors.Text;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = false;
        VesperWindowChrome.Brand(this);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(15), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        var heading = new Label { Text = title, Dock = DockStyle.Fill, AutoEllipsis = true, Font = new Font(Font, FontStyle.Bold) };
        _files.Dock = DockStyle.Fill;
        _files.AllowUserToAddRows = _files.AllowUserToDeleteRows = _files.AllowUserToResizeRows = false;
        _files.AllowUserToOrderColumns = false;
        _files.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _files.MultiSelect = false;
        _files.RowTemplate.Height = 30;
        _files.ColumnHeadersHeight = 32;
        _files.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _files.BorderStyle = BorderStyle.None;
        _files.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _files.GridColor = colors.Secondary;
        _files.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        _files.RowHeadersVisible = false; _files.AutoGenerateColumns = false; _files.BackgroundColor = colors.Surface;
        _files.DefaultCellStyle.BackColor = colors.Surface; _files.DefaultCellStyle.ForeColor = colors.Text;
        _files.EnableHeadersVisualStyles = false;
        _files.ColumnHeadersDefaultCellStyle.BackColor = colors.Secondary;
        _files.ColumnHeadersDefaultCellStyle.ForeColor = colors.Text;
        _files.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Get", Width = 64 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "File", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true });
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Size", Width = 105, ReadOnly = true });
        _files.Columns.Add(new DataGridViewComboBoxColumn { HeaderText = "Priority", Width = 105, DataSource = new[] { "Low", "Normal", "High" } });
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Progress", Width = 95, ReadOnly = true, Visible = existing });
        foreach (var file in files)
        {
            int i = _files.Rows.Add(file.Priority != Priority.DoNotDownload, file.Path, Formatting.Bytes(file.Length),
                file.Priority == Priority.High ? "High" : file.Priority == Priority.Low ? "Low" : "Normal", $"{file.Percent:0.0}%");
            _files.Rows[i].Tag = file;
        }
        _files.CurrentCellDirtyStateChanged += (_, _) => { if (_files.IsCurrentCellDirty) _files.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _files.CellValueChanged += (_, _) => RefreshSummary();
        var dest = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        dest.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        dest.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dest.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        dest.Controls.Add(new Label { Text = "Save in", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        _folder.Text = folder; _folder.Dock = DockStyle.Fill; _folder.ReadOnly = existing;
        _folder.BackColor = colors.Secondary; _folder.ForeColor = colors.Text;
        dest.Controls.Add(_folder, 1, 0);
        var browse = new VesperButton { Text = "Browse", Dock = DockStyle.Fill, Enabled = !existing };
        browse.Click += (_, _) => { using var picker = new FolderBrowserDialog { SelectedPath = _folder.Text };
            if (picker.ShowDialog(this) == DialogResult.OK) _folder.Text = picker.SelectedPath; };
        dest.Controls.Add(browse, 2, 0);
        var line = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        line.Controls.Add(_summary); line.Controls.Add(_seed);
        _seed.Checked = seed;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        _accept.Text = existing ? "Apply" : "Download"; _accept.Size = new Size(106, 33);
        var cancel = new VesperButton { Text = "Cancel", Size = new Size(100, 33), DialogResult = DialogResult.Cancel };
        var all = new VesperButton { Text = "Select all", Size = new Size(100, 33) };
        var none = new VesperButton { Text = "Select none", Size = new Size(110, 33) };
        all.Click += (_, _) => { foreach (DataGridViewRow row in _files.Rows) row.Cells[0].Value = true; };
        none.Click += (_, _) => { foreach (DataGridViewRow row in _files.Rows) row.Cells[0].Value = false; };
        _accept.Click += (_, _) =>
        {
            _files.EndEdit();
            Selection = _files.Rows.Cast<DataGridViewRow>().ToDictionary(row => ((TorrentFileView)row.Tag!).Path,
                row => row.Cells[0].Value is true ? (row.Cells[3].Value as string) switch
                { "High" => Priority.High, "Low" => Priority.Low, _ => Priority.Normal } : Priority.DoNotDownload);
            if (Selection.Values.All(p => p == Priority.DoNotDownload)) return;
            if (!PathSafety.TryGetFullPath(Destination, out _, out string error))
            { VesperMessageBox.Show(this, error, "Invalid destination", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            DialogResult = DialogResult.OK; Close();
        };
        buttons.Controls.AddRange([_accept, cancel, all, none]);
        layout.Controls.Add(heading, 0, 0); layout.Controls.Add(_files, 0, 1); layout.Controls.Add(dest, 0, 2);
        layout.Controls.Add(line, 0, 3); layout.Controls.Add(buttons, 0, 4);
        Controls.Add(layout);
        CancelButton = cancel;
        RefreshSummary();
        VesperDialogChrome.Attach(this, "Torrent files", colors, VesperIcon.Download);
    }
    private void RefreshSummary()
    {
        var selected = _files.Rows.Cast<DataGridViewRow>().Where(row => row.Cells[0].Value is true).ToArray();
        _summary.Text = $"{selected.Length} of {_files.Rows.Count} files · {Formatting.Bytes(selected.Sum(row => ((TorrentFileView)row.Tag!).Length))}   ";
        _accept.Enabled = selected.Length > 0;
    }
}
