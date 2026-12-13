using System.Reflection;
using System.Runtime.ExceptionServices;
using VESPER;

namespace Vesper.Windows.Tests;

public sealed class DownloadGridTests
{
    [Fact]
    public void DormantRowLoadsTheProtectedAddressOnlyForAnAddressSearch()
    {
        const string address = "https://downloads.example.test/files/installer.exe?token=private-value";
        var snapshot = new Vesper.Engine.JobSnapshot
        {
            FileName = "installer.exe",
            State = Vesper.Engine.JobState.Completed,
            DeferredSource = new(Vesper.Engine.ProtectedMediaState.ParseCiphertext(Vesper.Engine.ProtectedMediaState.Protect(address)!))
        };

        DownloadItem item = DownloadItem.From(snapshot);
        Assert.True(item.MatchesSearch("installer"));
        Assert.True(snapshot.SourceNeedsLoading);
        Assert.True(item.MatchesSearch("downloads.example.test/files"));
        Assert.False(snapshot.SourceNeedsLoading);
        Assert.False(item.MatchesSearch("private-value"));
        Assert.Equal(address, item.SourceUrl);
    }

    [Fact]
    public void SearchFindsMediaDetailsAndPublicSourceAddressWithoutIndexingQueryTokens()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "quiet-evening.m4a",
            SourceUrl = "https://cdn.example.test/audio/quiet-evening.m4a?token=private-value",
            OriginalPageUrl = "https://bandcamp.com/album/quiet-evening?signature=private-value",
            MediaProvider = "Bandcamp",
            MediaId = "album-481",
            MediaQuality = "audio",
            MediaFormatId = "mp4a.40.2",
            Category = "Music",
            ContentType = "audio/mp4",
            State = Vesper.Engine.JobState.Completed
        });

        Assert.True(item.MatchesSearch("bandcamp"));
        Assert.True(item.MatchesSearch("quiet-evening"));
        Assert.True(item.MatchesSearch("album-481"));
        Assert.True(item.MatchesSearch("music"));
        Assert.True(item.MatchesSearch("completed"));
        Assert.False(item.MatchesSearch("private-value"));
        Assert.False(item.MatchesSearch("not-in-this-download"));
    }

    [Fact]
    public void SearchAddressChangesWhenAJobSourceIsRefreshed()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "installer.exe",
            SourceUrl = "https://old.example.test/file?token=old-secret",
            State = Vesper.Engine.JobState.Paused
        });

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "installer.exe",
            SourceUrl = "https://new.example.test/files/installer.exe?token=new-secret",
            State = Vesper.Engine.JobState.Paused
        });

        Assert.False(item.MatchesSearch("old.example.test"));
        Assert.True(item.MatchesSearch("new.example.test"));
        Assert.False(item.MatchesSearch("new-secret"));
    }

    [Fact]
    public void SearchIndexTracksMetadataAndSourceChangesWithoutIndexingQueryTokens()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "episode.mp3",
            SourceUrl = "https://old.example.test/file.mp3?token=old-secret",
            MediaProvider = "Old Provider",
            MediaId = "old-id",
            Category = "Music",
            State = Vesper.Engine.JobState.Queued
        });

        const string metadataTerm = "new provider";
        JobStatus previousStatus = item.Status;
        string previousName = item.Name;
        long previousSize = item.SizeBytes;
        bool previouslyMatched = item.MatchesSearch(metadataTerm);

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "episode.mp3",
            SourceUrl = "https://old.example.test/file.mp3?token=new-secret",
            MediaProvider = "New Provider",
            MediaId = "new-id",
            Category = "Podcasts",
            State = Vesper.Engine.JobState.Queued
        });

        Assert.False(item.MatchesSearch("old provider"));
        Assert.False(item.MatchesSearch("old-id"));
        Assert.True(item.MatchesSearch("new provider"));
        Assert.True(Form1.NeedsListRefresh(item, previousStatus, previousName, previousSize,
            previouslyMatched, metadataTerm, sortBySize: false));
        Assert.True(item.MatchesSearch("new-id"));
        Assert.True(item.MatchesSearch("podcasts"));
        Assert.True(item.MatchesSearch("old.example.test"));
        Assert.False(item.MatchesSearch("old-secret"));
        Assert.False(item.MatchesSearch("new-secret"));

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "episode.mp3",
            SourceUrl = "https://new.example.test/file.mp3?token=latest-secret",
            MediaProvider = "New Provider",
            MediaId = "new-id",
            Category = "Podcasts",
            State = Vesper.Engine.JobState.Queued
        });

        Assert.False(item.MatchesSearch("old.example.test"));
        Assert.True(item.MatchesSearch("new.example.test"));
        Assert.False(item.MatchesSearch("latest-secret"));
    }

    [Fact]
    public void SuspendedPresentationRetainsSelectionAndReconcilesCurrentModelOnWake()
    {
        RunOnSta(() =>
        {
            using var form = new Form1(new VesperPreferences(), null, startHidden: false);
            var grid = (DownloadGrid)typeof(Form1).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var old = new DownloadItem { Id = Guid.NewGuid(), Name = "old.zip", Status = JobStatus.Queued };
            var next = new DownloadItem { Id = Guid.NewGuid(), Name = "new.zip", Status = JobStatus.Completed };
            form.LoadPreviewRows([old]);
            grid.CheckAllVisible();
            var posters = (Dictionary<string, Bitmap?>)typeof(DownloadGrid).GetField("_posters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(grid)!;
            using var bitmap = new Bitmap(220, 124);
            posters.Add("fixture", bitmap);

            form.SetPresentationSuspended(true);
            Assert.Empty(posters);
            Assert.Throws<ArgumentException>(() => bitmap.GetPixel(0, 0));
            Assert.Null(typeof(Form1).GetField("_sortedFilterItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form));
            form.LoadPreviewRows([old, next]);
            Assert.Same(old, Assert.Single(grid.VisibleItems));
            Assert.True(grid.IsChecked(old));

            form.SetPresentationSuspended(false);
            Assert.Equal(2, grid.VisibleItems.Count);
            Assert.Contains(grid.VisibleItems, row => row.Id == next.Id);
            Assert.True(grid.IsChecked(old));
            Assert.Equal(1, grid.CheckedCount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstShowUsesSelectedThemeAndLiveSwitchPreservesPresentation(bool dark)
    {
        RunOnSta(() =>
        {
            var prefs = new VesperPreferences { Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light };
            using var form = new Form1(prefs, null, startHidden: false);
            T Field<T>(string name) where T : class => (T)typeof(Form1)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var grid = Field<DownloadGrid>("_grid");
            var row = new DownloadItem { Id = Guid.NewGuid(), Name = "retained.zip", Status = JobStatus.Completed };
            form.LoadPreviewRows([row]);
            grid.CheckAllVisible();

            void AssertPalette()
            {
                VesperPalette expected = UiKit.Palette(prefs);
                Assert.Equal(expected.Back.ToArgb(), form.BackColor.ToArgb());
                Assert.Equal(expected.Surface.ToArgb(), Field<Control>("_mast").BackColor.ToArgb());
                Assert.Equal((expected.Botanical ? expected.Surface : expected.Back).ToArgb(), Field<Control>("_toolbar").BackColor.ToArgb());
                Assert.Equal(expected.Surface.ToArgb(), Field<TextBox>("_search").BackColor.ToArgb());
                Assert.Equal(expected.Surface.ToArgb(), Field<VesperSearchFrame>("_searchFrame").FillColor.ToArgb());
                Assert.Equal(expected.Surface.ToArgb(), grid.BackColor.ToArgb());
                Assert.Equal((expected.Botanical ? expected.Surface : expected.Secondary).ToArgb(), Field<Control>("_footer").BackColor.ToArgb());
            }

            Assert.False(form.Visible);
            AssertPalette();
            bool shownWithTheme = false;
            form.VisibleChanged += (_, _) =>
            {
                if (!form.Visible) return;
                AssertPalette();
                shownWithTheme = true;
            };
            form.ShowFromTray();
            Assert.True(shownWithTheme);

            prefs.Theme = dark ? ThemeChoice.Light : ThemeChoice.Dark;
            form.RefreshPreviewAppearance();
            Assert.True(form.Visible);
            AssertPalette();
            Assert.Same(row, Assert.Single(grid.VisibleItems));
            Assert.True(grid.IsChecked(row));

            prefs.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light;
            form.RefreshPreviewAppearance();
            Assert.True(form.Visible);
            AssertPalette();
            Assert.True(grid.IsChecked(row));
            form.Hide();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrayWakeRestoresPresentationBeforeExposingWindow(bool minimized)
    {
        RunOnSta(() =>
        {
            using var form = new Form1(new VesperPreferences { Theme = ThemeChoice.Dark },
                null, startHidden: false);
            var grid = (DownloadGrid)typeof(Form1).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var suspended = typeof(Form1).GetField("_presentationSuspended", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var row = new DownloadItem { Id = Guid.NewGuid(), Name = "retained.zip", Status = JobStatus.Completed };
            if (minimized) form.WindowState = FormWindowState.Minimized;
            form.SetPresentationSuspended(true);
            form.LoadPreviewRows([row]);
            Assert.Empty(grid.VisibleItems);
            bool visible = false;
            form.VisibleChanged += (_, _) =>
            {
                if (!form.Visible) return;
                visible = true;
                Assert.False((bool)suspended.GetValue(form)!);
                Assert.Same(row, Assert.Single(grid.VisibleItems));
            };
            form.ShowFromTray();
            Assert.True(visible);
            Assert.False((bool)suspended.GetValue(form)!);
            Assert.Equal(FormWindowState.Normal, form.WindowState);
            Assert.Same(row, Assert.Single(grid.VisibleItems));
            form.Hide();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BotanicalSurfacesAndSourceArtSurviveTrayWake(bool dark)
    {
        RunOnSta(() =>
        {
            var prefs = new VesperPreferences { Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light, Botanical = true };
            using var form = new Form1(prefs, null, startHidden: false);
            T Field<T>(string name) where T : class => (T)typeof(Form1)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var mast = Field<VesperPanel>("_mast");
            var footer = Field<VesperPanel>("_footer");
            var icon = Field<PictureBox>("_brandIcon");
            var art = Field<BotanicalArt>("_botanicalArt");
            var source = icon.Image;
            var top = Assert.IsType<Bitmap>(mast.PrepareDecoration());
            var bottom = Assert.IsType<Bitmap>(footer.PrepareDecoration());
            Assert.NotNull(source);
            Assert.Equal(255, top.GetPixel(0, 0).A);
            Assert.Equal(255, bottom.GetPixel(0, 0).A);
            form.ShowFromTray();
            top = Assert.IsType<Bitmap>(mast.PrepareDecoration());
            bottom = Assert.IsType<Bitmap>(footer.PrepareDecoration());
            for (int i = 0; i < 3; i++)
            {
                form.Hide();
                form.SetPresentationSuspended(true);
                Assert.Same(art, Field<BotanicalArt>("_botanicalArt"));
                Assert.Same(source, icon.Image);
                Assert.Same(top, mast.PrepareDecoration());
                Assert.Same(bottom, footer.PrepareDecoration());
                form.ShowFromTray();
                Assert.Same(top, mast.PrepareDecoration());
                Assert.Same(bottom, footer.PrepareDecoration());
            }
            prefs.Theme = dark ? ThemeChoice.Light : ThemeChoice.Dark;
            form.RefreshPreviewAppearance();
            Assert.NotSame(top, mast.PrepareDecoration());
            Assert.NotSame(bottom, footer.PrepareDecoration());
            Assert.Same(source, icon.Image);
            var current = footer.PrepareDecoration();
            form.Width += 60;
            Assert.NotSame(current, footer.PrepareDecoration());
            prefs.Botanical = false;
            form.RefreshPreviewAppearance();
            Assert.Null(icon.Image);
            Assert.Null(mast.PrepareDecoration());
            Assert.Null(footer.PrepareDecoration());
            form.Hide();
        });
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetUpdateRect(IntPtr hwnd, out NativeRect rect, bool erase);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    private static List<string> DirtyVisibleControls(Control root)
    {
        var dirty = new List<string>();
        void Visit(Control c)
        {
            if (!c.Visible) return;
            if (c.IsHandleCreated && GetUpdateRect(c.Handle, out _, false))
                dirty.Add(string.IsNullOrEmpty(c.Name) ? c.GetType().Name : c.Name);
            foreach (Control child in c.Controls) Visit(child);
        }
        Visit(root);
        return dirty;
    }

    private static int GetCloakedState(Form form)
    {
        const int DWMWA_CLOAKED = 14;
        return DwmGetWindowAttribute(form.Handle, DWMWA_CLOAKED, out int value, sizeof(int)) >= 0 ? value : 0;
    }

    [Fact]
    public void ShowFromTrayPaintsEntireVisibleTreeBeforeRevealAndUncloaks()
    {
        RunOnSta(() =>
        {
            var prefs = new VesperPreferences { Theme = ThemeChoice.Dark, Botanical = true };
            using var form = new Form1(prefs, null, startHidden: false);
            T Field<T>(string name) where T : Control => (T)typeof(Form1)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

            var rows = Enumerable.Range(0, 50)
                .Select(i => new DownloadItem { Id = Guid.NewGuid(), Name = $"track-{i:D2}.mkv", Status = JobStatus.Completed })
                .ToList();
            form.LoadPreviewRows(rows);

            // First reveal
            form.ShowFromTray();
            IntPtr hwnd = form.Handle;
            Assert.True(form.Visible);
            Assert.Equal(0, GetCloakedState(form));
            Assert.Empty(DirtyVisibleControls(form));
            Application.DoEvents();

            // Simulate user interaction (search, filter, sort, scroll) before closing to tray
            var search = Field<TextBox>("_search");
            var filter = Field<VesperChoice>("_filter");
            var sort = Field<VesperChoice>("_sort");
            var grid = Field<DownloadGrid>("_grid");
            search.Focus();
            search.Text = "track-";
            Application.DoEvents();
            filter.SelectedIndex = 4;
            sort.SelectedIndex = 1;
            grid.Reveal(rows[35].Id);
            Application.DoEvents();

            // Hide to tray and restore: every visible control must be painted synchronously before ShowFromTray returns.
            form.Hide();
            form.SetPresentationSuspended(true);
            Application.DoEvents();

            form.ShowFromTray();
            Assert.True(form.Visible);
            Assert.Equal(hwnd, form.Handle);
            Assert.Equal(FormWindowState.Normal, form.WindowState);
            Assert.Equal(0, GetCloakedState(form));
            Assert.Empty(DirtyVisibleControls(form));

            // Restoring from minimized also paints synchronously and uncloaks.
            form.WindowState = FormWindowState.Minimized;
            form.SetPresentationSuspended(true);
            Application.DoEvents();

            form.ShowFromTray();
            Assert.True(form.Visible);
            Assert.Equal(FormWindowState.Normal, form.WindowState);
            Assert.Equal(0, GetCloakedState(form));
            Assert.Empty(DirtyVisibleControls(form));

            // Maximized state survives hide/show from tray cleanly.
            form.WindowState = FormWindowState.Maximized;
            Application.DoEvents();
            form.Hide();
            form.SetPresentationSuspended(true);
            Application.DoEvents();

            form.ShowFromTray();
            Assert.True(form.Visible);
            Assert.Equal(FormWindowState.Maximized, form.WindowState);
            Assert.Equal(0, GetCloakedState(form));
            Assert.Empty(DirtyVisibleControls(form));

            // Already-visible ShowFromTray keeps window visible and uncloaked.
            form.ShowFromTray();
            Assert.True(form.Visible);
            Assert.Equal(0, GetCloakedState(form));

            // RevealPainted always uncloaks even if the reveal callback throws.
            form.WindowState = FormWindowState.Normal;
            form.Hide();
            Assert.Throws<InvalidOperationException>(() =>
                VesperWindowChrome.RevealPainted(form, () => throw new InvalidOperationException("boom")));
            Assert.Equal(0, GetCloakedState(form));
            form.Hide();
        });
    }

    [Fact]
    public void StartHiddenFirstTrayWakePaintsSynchronouslyWithoutChildCompositing()
    {
        RunOnSta(() =>
        {
            const int GWL_EXSTYLE = -20, WS_EX_COMPOSITED = 0x02000000;
            using var form = new Form1(new VesperPreferences { Theme = ThemeChoice.Dark, Botanical = true }, null, startHidden: true);
            T Field<T>(string name) where T : Control => (T)typeof(Form1)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            bool Composited(Control control) => (GetWindowLong(control.Handle, GWL_EXSTYLE) & WS_EX_COMPOSITED) != 0;

            Assert.False(form.Visible);
            form.ShowFromTray();
            Assert.True(form.Visible);
            Assert.Equal(0, GetCloakedState(form));
            Assert.Empty(DirtyVisibleControls(form));
            Assert.False(Composited(form));
            Assert.False(Composited(Field<VesperPanel>("_mast")));
            Assert.False(Composited(Field<VesperPanel>("_footer")));
            Assert.False(Composited(Field<DownloadGrid>("_grid")));
            Assert.False(Composited(Field<Panel>("_toolbar")));
            form.Hide();
        });
    }

    [Fact]
    public void CachedDecorationIsOpaqueAndChildSamplesTheSamePixels()
    {
        RunOnSta(() =>
        {
            using var panel = new VesperPanel { Size = new Size(100, 50), BackColor = Color.FromArgb(30, 40, 50), CacheDecoration = true };
            using var child = new VesperSurfaceLabel { Location = new Point(10, 7), Size = new Size(25, 20), AutoSize = false };
            panel.Controls.Add(child);
            int draws = 0;
            panel.Decoration = (g, _) =>
            {
                draws++;
                using var brush = new SolidBrush(Color.FromArgb(128, 180, 200, 240));
                g.FillRectangle(brush, 12, 9, 20, 12);
            };
            var cached = Assert.IsType<Bitmap>(panel.PrepareDecoration());
            Assert.Equal(1, draws);
            using var sample = new Bitmap(child.Width, child.Height);
            using (var g = Graphics.FromImage(sample))
                VesperPanel.PaintBackdrop(child, new PaintEventArgs(g, child.ClientRectangle));
            Assert.Equal(1, draws);
            for (int y = 0; y < sample.Height; y++)
                for (int x = 0; x < sample.Width; x++)
                    Assert.Equal(cached.GetPixel(x + child.Left, y + child.Top).ToArgb(), sample.GetPixel(x, y).ToArgb());
            panel.InvalidateDecoration();
            Assert.NotSame(cached, panel.PrepareDecoration());
            Assert.Equal(2, draws);
        });
    }

    [Fact]
    public void EverythingShowsTheEmptyStateWhenOnlyHiddenMissingFilesRemain()
    {
        RunOnSta(() =>
        {
            using var form = new Form1(new VesperPreferences { ShowMissingCompleted = false }, null, startHidden: false);
            var grid = (DownloadGrid)typeof(Form1).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var filter = (VesperChoice)typeof(Form1).GetField("_filter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            var search = (TextBox)typeof(Form1).GetField("_search", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            form.LoadPreviewRows([new DownloadItem { Id = Guid.NewGuid(), Name = "gone.mp4", Status = JobStatus.Missing }]);
            Assert.Empty(grid.VisibleItems);
            Assert.Equal("No downloads yet", grid.EmptyTitle);
            Assert.NotEmpty(grid.EmptyHint);

            filter.SelectedIndex = 4;
            Assert.Equal("No matching downloads", grid.EmptyTitle);
            filter.SelectedIndex = 0;
            search.Text = "gone";
            typeof(Form1).GetMethod("RefreshList", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
            Assert.Equal("No matching downloads", grid.EmptyTitle);
        });
    }

    [Fact]
    public void Ten_thousand_downloads_keep_search_order_and_selection_by_download_id()
    {
        RunOnSta(() =>
        {
            using var form = new Form1(new VesperPreferences(), null, startHidden: false);
            _ = form.Handle;
            DownloadItem[] rows = Enumerable.Range(0, 10_000).Select(index => DownloadItem.From(new Vesper.Engine.JobSnapshot
            {
                Id = Guid.NewGuid(),
                FileName = $"download-{index:D5}.bin",
                SourceUrl = $"https://cdn.example.test/files/{index:D5}.bin?token=private-{index}",
                TotalBytes = 10_000 - index,
                State = index % 2 == 0 ? Vesper.Engine.JobState.Completed : Vesper.Engine.JobState.Paused,
                CreatedUtc = DateTime.UnixEpoch.AddMinutes(index)
            })).ToArray();
            form.LoadPreviewRows(rows);

            DownloadGrid grid = (DownloadGrid)typeof(Form1).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(form)!;
            VesperChoice sort = (VesperChoice)typeof(Form1).GetField("_sort", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(form)!;
            VesperChoice filter = (VesperChoice)typeof(Form1).GetField("_filter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(form)!;
            DownloadItem target = rows[7_500];

            Assert.Equal(10_000, grid.VisibleItems.Count);
            Assert.Equal(rows[^1].Id, grid.VisibleItems[0].Id);
            grid.CheckAllVisible();
            sort.SelectedIndex = 1;

            Assert.Equal(rows[0].Id, grid.VisibleItems[0].Id);
            Assert.Equal(10_000, grid.CheckedCount);
            Assert.Equal(target.Id, Assert.Single(rows, item => item.MatchesSearch("download-07500")).Id);
            Assert.DoesNotContain(rows, item => item.MatchesSearch("private-7500"));

            filter.SelectedIndex = 4;
            Assert.Equal(5_000, grid.VisibleItems.Count);
            Assert.Contains(grid.VisibleItems, item => item.Id == target.Id);
            Assert.True(grid.IsChecked(target));

            filter.SelectedIndex = 0;
            Assert.Equal(10_000, grid.VisibleItems.Count);
            Assert.Contains(grid.VisibleItems, item => item.Id == target.Id);
            Assert.True(grid.IsChecked(target));
        });
    }
    [Fact]
    public void SearchRebuildsWhenTheSourceStartsMatching()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            SourceUrl = "https://old.example.test/file",
            State = Vesper.Engine.JobState.Paused
        });

        const string searchTerm = "new.example.test";
        JobStatus previousStatus = item.Status;
        string previousName = item.Name;
        long previousSize = item.SizeBytes;
        bool previouslyMatched = item.MatchesSearch(searchTerm);

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            SourceUrl = "https://new.example.test/file?token=secret",
            State = Vesper.Engine.JobState.Paused
        });

        Assert.False(previouslyMatched);
        Assert.True(item.MatchesSearch(searchTerm));
        Assert.True(Form1.NeedsListRefresh(item, previousStatus, previousName,
            previousSize, previouslyMatched, searchTerm, sortBySize: false));
        Assert.False(item.MatchesSearch("secret"));
    }

    [Fact]
    public void SearchRebuildsWhenAReasonStopsMatching()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            Reason = "authentication needed",
            State = Vesper.Engine.JobState.Paused
        });

        const string searchTerm = "authentication";
        JobStatus previousStatus = item.Status;
        string previousName = item.Name;
        long previousSize = item.SizeBytes;
        bool previouslyMatched = item.MatchesSearch(searchTerm);

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            Reason = "ready",
            State = Vesper.Engine.JobState.Paused
        });

        Assert.True(previouslyMatched);
        Assert.False(item.MatchesSearch(searchTerm));
        Assert.True(Form1.NeedsListRefresh(item, previousStatus, previousName,
            previousSize, previouslyMatched, searchTerm, sortBySize: false));
    }

    [Fact]
    public void SizeSortRefreshesUnknownSizeWithoutRebuildingOtherViews()
    {
        DownloadItem item = DownloadItem.From(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            State = Vesper.Engine.JobState.Downloading,
            CommittedBytes = 10
        });

        JobStatus previousStatus = item.Status;
        string previousName = item.Name;
        long previousSize = item.SizeBytes;
        const string searchTerm = "sample";
        bool previouslyMatched = item.MatchesSearch(searchTerm);

        item.UpdateFrom(new Vesper.Engine.JobSnapshot
        {
            FileName = "sample.bin",
            State = Vesper.Engine.JobState.Downloading,
            CommittedBytes = 40
        });

        Assert.False(Form1.NeedsListRefresh(item, previousStatus, previousName,
            previousSize, previouslyMatched, searchTerm, sortBySize: false));
        Assert.True(Form1.NeedsListRefresh(item, previousStatus, previousName,
            previousSize, previouslyMatched, searchTerm, sortBySize: true));
    }

    [Fact]
    public void RevealScrollsToAnExistingRow()
    {
        using var grid = new DownloadGrid { Size = new Size(640, 300) };
        grid.CreateControl();
        DownloadItem[] items = Enumerable.Range(0, 50)
            .Select(_ => new DownloadItem { Id = Guid.NewGuid(), Name = "download.bin" })
            .ToArray();
        grid.SetItems(items);

        Assert.True(grid.Reveal(items[30].Id));
        Assert.True(grid.ScrollOffset > 0);
        Assert.False(grid.Reveal(Guid.NewGuid()));
    }

    [Fact]
    public void Wheel_and_scrollbar_move_rows_without_invalidating_the_fixed_header()
    {
        RunOnSta(() =>
        {
            using var form = new Form { ClientSize = new Size(640, 320), StartPosition = FormStartPosition.Manual,
                Location = new Point(-2000, -2000), ShowInTaskbar = false };
            using var grid = new DownloadGrid { Dock = DockStyle.Fill };
            form.Controls.Add(grid);
            var items = new List<DownloadItem>();
            for (int i = 0; i < 200; i++)
                items.Add(DownloadItem.From(new Vesper.Engine.JobSnapshot { FileName = $"file-{i}.bin" }));
            grid.SetItems(items);
            form.Show();
            Application.DoEvents();

            var bar = Assert.Single(grid.Controls.OfType<VScrollBar>());
            Assert.True(bar.Visible);
            var invalidated = new List<Rectangle>();
            grid.Invalidated += (_, e) => invalidated.Add(e.InvalidRect);
            int mouseX = 24, mouseY = bar.Top + 10;
            typeof(DownloadGrid).GetMethod("OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(grid, [new MouseEventArgs(MouseButtons.None, 0, mouseX, mouseY, 0)]);
            var hoverRow = typeof(DownloadGrid).GetField("_hoverRow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int previousHover = (int)hoverRow.GetValue(grid)!;
            Assert.Equal(0, previousHover);
            const int WM_MOUSEWHEEL = 0x020A;
            IntPtr oneNotchDown = unchecked((IntPtr)(int)0xFF880000); // wheel delta -120 in the high word
            Point screenPointer = grid.PointToScreen(new Point(mouseX, mouseY));
            IntPtr wheelLocation = unchecked((IntPtr)((ushort)screenPointer.X | (uint)(ushort)screenPointer.Y << 16));
            SendMessage(grid.Handle, WM_MOUSEWHEEL, oneNotchDown, wheelLocation);
            if (SystemInformation.MouseWheelScrollLines != 0)
            {
                Assert.True(grid.ScrollOffset > 0);
                var hit = typeof(DownloadGrid).GetMethod("Hit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                int expectedHover = ((ValueTuple<int, int>)hit.Invoke(grid, [new Point(mouseX, mouseY)])!).Item1;
                Assert.Equal(expectedHover, hoverRow.GetValue(grid));
                Assert.NotEqual(previousHover, expectedHover);
            }
            bar.Value = Math.Min(200, bar.Maximum - bar.LargeChange + 1);
            Assert.Equal(bar.Value, grid.ScrollOffset);
            Assert.NotEmpty(invalidated);
            Assert.All(invalidated, dirty => Assert.True(dirty.Top >= bar.Top));
            grid.SetItems([]);
            Assert.False(bar.Visible);
            Assert.Equal(0, grid.ScrollOffset);
        });
    }

    [Fact]
    public void EmptyIllustrationLoadsOnlyForTheActualEmptyInbox()
    {
        RunOnSta(() =>
        {
            using var image = new Bitmap(100, 40);
            using var grid = new DownloadGrid { Size = new Size(640, 320) };
            int loads = 0;
            grid.LoadEmptyIllustration = () => { loads++; return image; };
            using var canvas = new Bitmap(grid.Width, grid.Height);

            grid.EmptyTitle = "No downloads yet";
            grid.SetItems([new DownloadItem { Id = Guid.NewGuid(), Name = "download.bin" }]);
            grid.DrawToBitmap(canvas, grid.ClientRectangle);
            Assert.Equal(0, loads);

            grid.SetItems([]);
            grid.EmptyTitle = "No matching downloads";
            grid.DrawToBitmap(canvas, grid.ClientRectangle);
            Assert.Equal(0, loads);

            grid.EmptyTitle = "No downloads yet";
            grid.DrawToBitmap(canvas, grid.ClientRectangle);
            Assert.True(loads > 0);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void ProgressChangesReadEachIdOnceAndInvalidateOnlyVisibleMatches(int batchSize)
    {
        RunOnSta(() =>
        {
            using var grid = new DownloadGrid { Size = new Size(640, 320) };
            grid.CreateControl();
            var items = Enumerable.Range(0, 100)
                .Select(i => new DownloadItem { Id = Guid.NewGuid(), Name = $"file-{i}.bin" }).ToArray();
            grid.SetItems(items);
            Guid[] changes = Enumerable.Repeat(items[1].Id, batchSize).ToArray();
            if (batchSize > 1) changes[^1] = items[^1].Id;
            var invalidated = new List<Rectangle>();
            grid.Invalidated += (_, e) => invalidated.Add(e.InvalidRect);
            int inspected = 0;

            grid.RefreshRows(changes, id => { inspected++; return id; });

            Assert.Equal(batchSize, inspected);
            Rectangle row = Assert.Single(invalidated);
            Assert.True(row.Top > 0);
            Assert.True(row.Bottom <= grid.ClientSize.Height);
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void Keyboard_focus_stays_with_the_same_download_when_rows_reorder()
    {
        var first = new DownloadItem { Id = Guid.NewGuid(), Name = "first.bin" };
        var focused = new DownloadItem { Id = Guid.NewGuid(), Name = "focused.bin" };
        var last = new DownloadItem { Id = Guid.NewGuid(), Name = "last.bin" };
        using var grid = new DownloadGrid { Size = new Size(640, 300) };
        grid.CreateControl();
        grid.SetItems([first, focused, last]);
        Assert.True(grid.Reveal(focused.Id));
        var refreshedFocused = new DownloadItem { Id = focused.Id, Name = "focused-refresh.bin" };
        grid.SetItems(
        [
            new DownloadItem { Id = last.Id, Name = "last-refresh.bin" },
            new DownloadItem { Id = first.Id, Name = "first-refresh.bin" },
            refreshedFocused
        ]);

        DownloadItem? opened = null;
        grid.DetailsRequested += item => opened = item;
        var onKeyDown = typeof(DownloadGrid).GetMethod("OnKeyDown",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        onKeyDown.Invoke(grid, [new KeyEventArgs(Keys.Enter)]);

        Assert.Equal(focused.Id, opened?.Id);
        Assert.Equal("focused-refresh.bin", opened?.Name);
    }

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The search test did not complete.");
        failure?.Throw();
    }
}
