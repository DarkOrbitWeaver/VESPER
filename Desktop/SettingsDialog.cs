using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Vesper.Engine;
using static VESPER.Dialogs;

namespace VESPER;

internal sealed class SettingsDialog : VesperDialog
{
    internal SettingsDialog(VesperPreferences preferences, DownloadEngine engine,
        Func<Window, Task> import, Func<Window, Task> export) : base("Settings", 746, 633, Glyph.Gear, "VESPER  /  Settings")
    {
        VesperPreferences draft = preferences.Clone();
        var status = Text("", true);
        var navigation = new StackPanel { Spacing = 6, Margin = new Thickness(10, 22, 10, 0) };
        TextBlock heading = Heading("Settings");
        heading.Margin = new Thickness(10, 0, 0, 29);
        navigation.Children.Add(heading);
        var sidebar = new Border { Child = navigation, BorderThickness = new Thickness(0, 0, 1, 0) };
        sidebar[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperBack");
        sidebar[!Border.BorderBrushProperty] = new DynamicResourceExtension("VesperDivider");
        var pageHost = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        content.Children.Add(pageHost);
        status.Margin = new Thickness(24, 0, 24, 7);
        Grid.SetRow(status, 1);
        content.Children.Add(status);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("166,*") };
        layout.Children.Add(sidebar);
        Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        BodyHost.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        BodyHost.Content = layout;
        var validators = new List<Func<string?>>();
        Button? activePage = null;

        StackPanel Page(string title, Glyph symbol)
        {
            var panel = new StackPanel { Spacing = 9, Margin = new Thickness(24, 20, 25, 14) };
            panel.Children.Add(Heading(title));
            var item = new Button
            {
                Content = Row(VesperGlyph.Create(symbol, 17), Text(title)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Classes = { "quiet", "settings-page" }
            };
            AutomationProperties.SetName(item, title);
            void ShowPage()
            {
                activePage?.Classes.Remove("current");
                activePage = item;
                item.Classes.Add("current");
                pageHost.Content = panel;
                pageHost.Offset = default;
            }
            item.Click += (_, _) => ShowPage();
            navigation.Children.Add(item);
            if (activePage is null) ShowPage();
            return panel;
        }
        void Check(Panel panel, string label, bool initial, Action<bool> change)
        {
            var control = new CheckBox { Content = label, IsChecked = initial };
            control.IsCheckedChanged += (_, _) => change(control.IsChecked == true);
            panel.Children.Add(control);
        }
        void Choice<T>(Panel panel, string label, T initial, T[] values, Action<T> change)
        {
            panel.Children.Add(Text(label));
            var control = new ComboBox { ItemsSource = values, SelectedIndex = Math.Max(0, Array.IndexOf(values, initial)), MinWidth = 175 };
            control.SelectionChanged += (_, _) => { if (control.SelectedItem is T value) change(value); };
            panel.Children.Add(control);
        }
        TextBox Input(Panel panel, string label, string value, Func<string, string?> read)
        {
            panel.Children.Add(Text(label));
            var box = new TextBox { Text = value };
            panel.Children.Add(box);
            validators.Add(() => read(box.Text?.Trim() ?? ""));
            return box;
        }
        void Number(Panel panel, string label, int current, int min, int max, Action<int> save) =>
            Input(panel, label, current.ToString(), value =>
            {
                if (!int.TryParse(value, out int number) || number < min || number > max)
                    return $"{label} must be between {min} and {max}.";
                save(number);
                return null;
            });

        var general = Page("Downloads", Glyph.Download);
        var folder = Input(general, "Default download folder", draft.DefaultFolder, value =>
        {
            if (!PathSafety.TryGetFullPath(value, out string full, out string error)) return error;
            draft.DefaultFolder = full;
            return null;
        });
        general.Children.Add(AsyncButton("Choose folder…", async () =>
        {
            if (await ChooseFolder(this, "Default download folder", folder.Text) is { } picked) folder.Text = picked;
        }));
        TextBox template = Input(general, "File name template", draft.FileNameTemplate, value =>
        {
            if (!FileNames.TryValidateTemplate(value, out string error)) return error;
            draft.FileNameTemplate = value;
            return null;
        });
        template.Watermark = "{name} - {host}";
        var templatePreview = Text("", true);
        general.Children.Add(templatePreview);
        void UpdateTemplatePreview()
        {
            draft.FileNameTemplate = template.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(template.Text))
                templatePreview.Text = "Example: {name} - {host} → Coastal walk - media.example.mp4";
            else if (!FileNames.TryValidateTemplate(template.Text, out string problem))
                templatePreview.Text = "Template issue: " + problem;
            else
                templatePreview.Text = "Preview: " + FileNames.ApplyTemplate("Coastal walk.mp4", template.Text,
                    new Uri("https://media.example/"));
        }
        template.TextChanged += (_, _) => UpdateTemplatePreview();
        UpdateTemplatePreview();
        Check(general, "Create category subfolders", draft.CategoryFolders, value => draft.CategoryFolders = value);
        Check(general, "Show missing completed downloads", draft.ShowMissingCompleted, value => draft.ShowMissingCompleted = value);
        Check(general, "Notify when downloads finish", draft.NotifyOnFinish, value => draft.NotifyOnFinish = value);
        Check(general, "Play completion sound", draft.PlayCompletionSound, value => draft.PlayCompletionSound = value);
        general.Children.Add(Button("Preview sound", DesktopPlatform.PlayCompletionSound));
        Check(general, "Request taskbar attention on completion", draft.FlashTaskbarOnCompletion, value => draft.FlashTaskbarOnCompletion = value);
        Check(general, "Suggest copied download links", draft.WatchClipboard, value => draft.WatchClipboard = value);
        Check(general, "Close to the system tray when available", draft.CloseToTray, value => draft.CloseToTray = value);
        Check(general, "Open the latest folder when the queue finishes", draft.OpenFolderWhenQueueFinishes, value => draft.OpenFolderWhenQueueFinishes = value);
        Check(general, "Offer to sleep when the queue finishes", draft.SleepWhenQueueFinishes, value => draft.SleepWhenQueueFinishes = value);
        Check(general, "Offer to shut down when the queue finishes", draft.ShutdownWhenQueueFinishes, value => draft.ShutdownWhenQueueFinishes = value);

        var transfers = Page("Transfers", Glyph.Gauge);
        Number(transfers, "Simultaneous downloads", draft.ConcurrentTransfers, 1, 16, value => draft.ConcurrentTransfers = value);
        Number(transfers, "Maximum connections per download", draft.MaxConnectionsPerJob, 1, 8, value => draft.MaxConnectionsPerJob = value);
        Number(transfers, "Queue cap in KB/s (0 for unlimited)", draft.GlobalRateLimitKbs, 0, 10_000_000, value => draft.GlobalRateLimitKbs = value);
        Number(transfers, "Default transfer cap in KB/s (0 for unlimited)", draft.PerTransferRateLimitKbs, 0, 10_000_000, value => draft.PerTransferRateLimitKbs = value);
        Input(transfers, "Bandwidth presets in KB/s (comma separated)", string.Join(", ", draft.BandwidthPresetsKbs), value =>
        {
            string[] fields = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 8 || fields.Any(field => !int.TryParse(field, out int rate) || rate is < 1 or > 10_000_000))
                return "Enter up to 8 bandwidth presets between 1 and 10,000,000 KB/s.";
            List<int> presets = fields.Select(int.Parse).ToList();
            if (presets.Distinct().Count() != presets.Count)
                return "Bandwidth presets must be unique.";
            draft.BandwidthPresetsKbs = presets;
            return null;
        });
        Check(transfers, "Only start downloads during scheduled hours", draft.ScheduleEnabled, value => draft.ScheduleEnabled = value);
        Input(transfers, "Schedule start (HH:mm)", draft.ScheduleStart, value =>
        {
            if (!draft.ScheduleEnabled) return null;
            if (!TimeOnly.TryParse(value, out var time)) return "Enter a valid start time.";
            draft.ScheduleStart = time.ToString("HH:mm");
            return null;
        });
        Input(transfers, "Schedule end (HH:mm)", draft.ScheduleEnd, value =>
        {
            if (!draft.ScheduleEnabled) return null;
            if (!TimeOnly.TryParse(value, out var time)) return "Enter a valid end time.";
            draft.ScheduleEnd = time.ToString("HH:mm");
            return null;
        });
        Check(transfers, "Keep the computer awake during active downloads", draft.PreventSleep, value => draft.PreventSleep = value);

        var network = Page("Network", Glyph.Link);
        Choice(network, "Proxy", draft.ProxyMode, ["Direct", "System", "Custom"], value => draft.ProxyMode = value);
        Input(network, "Custom proxy address", draft.ProxyAddress, value =>
        {
            if (draft.ProxyMode == "Custom" && !UrlPolicy.TryParse(value, out _, out string error)) return error;
            draft.ProxyAddress = value;
            return null;
        });
        Check(network, "Allow direct file downloads from local devices", draft.AllowPrivateNetworks, value => draft.AllowPrivateNetworks = value);
        Check(network, "Pause on metered or unknown networks", draft.PauseOnMeteredNetwork, value => draft.PauseOnMeteredNetwork = value);
        Check(network, "Adaptive HTTP/2 (experimental)", draft.EnableAdaptiveHttp2, value => draft.EnableAdaptiveHttp2 = value);

        var appearance = Page("Appearance", Glyph.Leaf);
        Choice(appearance, "Theme", draft.Theme, Enum.GetValues<ThemeChoice>(), value => draft.Theme = value);
        Choice(appearance, "Download list density", draft.Density, Enum.GetValues<Density>(), value => draft.Density = value);
        Choice(appearance, "Motion", draft.Motion, Enum.GetValues<MotionChoice>(), value => draft.Motion = value);
        Check(appearance, "Botanical illustrations", draft.Botanical, value => draft.Botanical = value);

        var browser = Page("Browser", Glyph.Shield);
        Choice(browser, "When the browser sends a download", draft.BrowserAction, Enum.GetValues<BrowserAction>(), value => draft.BrowserAction = value);
        browser.Children.Add(Text("Ask lets you review each browser download. Download and Queue accept it automatically.", true));
        var registration = Text("", true);
        Button connect = null!, disconnect = null!;
        connect = AsyncButton("Connect browser helper", async () =>
        {
            var current = NativeHostSetup.RegistrationStatus;
            if (current is NativeHostRegistrationStatus.AnotherCopyRegistered or NativeHostRegistrationStatus.RepairRequired)
            {
                string detail = current == NativeHostRegistrationStatus.RepairRequired
                    ? "Repair rewrites the shared per-user browser helper manifest. It may replace a registration used by another VESPER copy. Continue?"
                    : "A different VESPER copy is registered. Replace the shared per-user browser helper registration with this copy?";
                string accept = current == NativeHostRegistrationStatus.RepairRequired ? "Repair registration" : "Replace registration";
                if (!await Confirm(this, "Connect browser helper", detail, accept)) return;
            }
            if (!NativeHostSetup.HostPresent)
            {
                await Message(this, "Browser helper", "This build does not include the browser helper files.");
                return;
            }
            string? error = current == NativeHostRegistrationStatus.RepairRequired
                ? NativeHostSetup.Repair() : NativeHostSetup.Register(current == NativeHostRegistrationStatus.AnotherCopyRegistered);
            RefreshRegistration();
            if (error is not null) await Message(this, "Browser helper", error);
        });
        disconnect = AsyncButton("Disconnect helper", async () =>
        {
            if (!await Confirm(this, "Disconnect browser helper", "Remove this copy's browser registration?", "Disconnect")) return;
            var error = NativeHostSetup.Unregister();
            RefreshRegistration();
            if (error is not null) await Message(this, "Browser helper", error);
        });
        void RefreshRegistration()
        {
            var current = NativeHostSetup.RegistrationStatus;
            registration.Text = !NativeHostSetup.HostPresent ? "Browser helper is missing." : current switch
            {
                NativeHostRegistrationStatus.Registered => "Connected to this copy of VESPER.",
                NativeHostRegistrationStatus.AnotherCopyRegistered => "A different copy of VESPER is registered.",
                NativeHostRegistrationStatus.RepairRequired => "Browser helper registration needs repair.",
                NativeHostRegistrationStatus.Unknown => "Browser helper registration could not be read.",
                _ => "Browser helper is ready to connect."
            };
            connect.Content = current == NativeHostRegistrationStatus.RepairRequired ? "Repair browser connection" : "Connect browser helper";
            connect.IsVisible = NativeHostSetup.HostPresent
                && current is not (NativeHostRegistrationStatus.Unknown or NativeHostRegistrationStatus.Registered);
            disconnect.IsVisible = NativeHostSetup.HostPresent && current == NativeHostRegistrationStatus.Registered;
        }
        RefreshRegistration();
        browser.Children.Add(registration);
        browser.Children.Add(Row(connect, disconnect));
        var openExtension = Button("Open extension files", () => TryOpen(NativeHostSetup.ExtensionFolder));
        openExtension.IsEnabled = NativeHostSetup.ExtensionPresent;
        browser.Children.Add(openExtension);
        browser.Children.Add(Text("Enable Developer mode in your Chromium browser's extensions page, then choose Load unpacked and select the extension folder.", true));

        var rules = Page("Site rules", Glyph.Layers);
        var ruleList = new ListBox { MaxHeight = 210 };
        var ruleDraft = new List<SiteRule>(draft.SiteRules);
        void RenderRules() => ruleList.ItemsSource = ruleDraft.Select(rule => rule.Host +
            (rule.AlwaysAudio ? "  ·  Audio" : "") + (rule.NeverCapture ? "  ·  Keep in browser" : "") +
            (rule.Folder is { } path ? "  ·  " + path : "")).ToArray();
        RenderRules();
        rules.Children.Add(ruleList);
        rules.Children.Add(Row(AsyncButton("Add rule…", () => EditRule(-1)), AsyncButton("Edit rule…", () => EditRule(ruleList.SelectedIndex)),
            Button("Remove rule", () =>
            {
                if (ruleList.SelectedIndex is int index && index >= 0)
                { ruleDraft.RemoveAt(index); RenderRules(); }
            })));
        async Task EditRule(int index)
        {
            if (index < 0 && ruleDraft.Count >= 100) { await Message(this, "Site rules", "Up to 100 rules can be saved."); return; }
            SiteRule? existing = index >= 0 ? ruleDraft[index] : null;
            var ruleDialog = new VesperDialog("Site rule", 540, 365);
            var host = new TextBox { Text = existing?.Host, Watermark = "Exact host, e.g. media.example.org" };
            var destination = new TextBox { Text = existing?.Folder, Watermark = "Optional download folder" };
            var audio = new CheckBox { Content = "Prefer audio-only media", IsChecked = existing?.AlwaysAudio };
            var browserOnly = new CheckBox { Content = "Keep automatic downloads in the browser", IsChecked = existing?.NeverCapture };
            var error = Text("", true);
            ruleDialog.Body.Children.Add(host);
            ruleDialog.Body.Children.Add(destination);
            ruleDialog.Body.Children.Add(AsyncButton("Choose folder…", async () =>
            {
                if (await ChooseFolder(ruleDialog, "Site download folder", destination.Text) is { } path) destination.Text = path;
            }));
            ruleDialog.Body.Children.Add(audio);
            ruleDialog.Body.Children.Add(browserOnly);
            ruleDialog.Body.Children.Add(error);
            ruleDialog.Footer.Children.Add(ruleDialog.CancelButton());
            ruleDialog.Footer.Children.Add(Button("Save rule", () =>
            {
                if (!SiteRule.TryNormalizeHost(host.Text, out string normalized)) { error.Text = "Enter an exact host name."; return; }
                string? path = null;
                if (!string.IsNullOrWhiteSpace(destination.Text) && !PathSafety.TryGetFullPath(destination.Text, out path, out string problem))
                { error.Text = problem; return; }
                if (path is null && audio.IsChecked != true && browserOnly.IsChecked != true)
                { error.Text = "Choose at least one setting for this host."; return; }
                ruleDialog.Close(new SiteRule { Host = normalized, Folder = path, AlwaysAudio = audio.IsChecked == true, NeverCapture = browserOnly.IsChecked == true });
            }, true));
            if (await Show<SiteRule?>(ruleDialog, this) is not { } result) return;
            if (index >= 0) ruleDraft.RemoveAt(index);
            ruleDraft.RemoveAll(rule => rule.Host == result.Host);
            ruleDraft.Add(result);
            RenderRules();
        }

        var support = Page("About", Glyph.Info);
        string version = Vesper.Shared.BuildInfo.Version(typeof(SettingsDialog).Assembly);
        support.Children.Add(Text(version, true));
        support.Children.Add(Row(AsyncButton("Import download list…", () => import(this)), AsyncButton("Export download list…", () => export(this))));
        support.Children.Add(AsyncButton("Export support bundle…", async () =>
        {
            try
            {
                if (await SaveFile(this, "Export support bundle", "vesper-support.zip", "zip") is { } path)
                    await Task.Run(() => Diagnostics.ExportBundle(engine, path, version));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Message(this, "Support bundle", ex.Message); }
        }));
        support.Children.Add(Button("Open data folder", () => TryOpen(EngineHost.DataDirectory)));
        support.Children.Add(AsyncButton("Check for updates", async () =>
        {
            try
            {
                var release = await ReleaseCheck.LatestAsync(EngineHost.MediaNetwork());
                if (await Confirm(this, "VESPER updates", $"Latest release {release.Tag}. This build is {version}.", "Open release page"))
                    TryOpen(release.Url);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { await Message(this, "VESPER updates", ex.Message); }
        }));
        void TryOpen(string path)
        {
            try { DesktopPlatform.OpenPath(path); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { status.Text = ex.Message; }
        }

        Footer.Children.Add(CancelButton());
        Footer.Children.Add(Button("Save settings", () =>
        {
            foreach (var validate in validators)
                if (validate() is { } error) { status.Text = error; return; }
            draft.SiteRules = SiteRule.Normalize(ruleDraft);
            Close(draft);
        }, true));
    }
}
