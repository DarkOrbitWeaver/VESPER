using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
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
        var openPages = new Dictionary<string, Action>();

        StackPanel Page(string title, Glyph symbol, string? intro = null)
        {
            var panel = new StackPanel { Spacing = 9, Margin = new Thickness(24, 20, 25, 14) };
            panel.Children.Add(Heading(title));
            if (intro is not null) panel.Children.Add(Text(intro, true));
            Section(panel);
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
            openPages.Add(title, ShowPage);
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
        static TextBlock Caption(string text)
        {
            var label = Text(text);
            label.FontWeight = FontWeight.Medium;
            return label;
        }
        static void Section(Panel panel, string? title = null, string? description = null)
        {
            var divider = new Border { Height = 1, Margin = new Thickness(0, 7) };
            divider[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperDivider");
            panel.Children.Add(divider);
            if (title is not null) panel.Children.Add(Caption(title));
            if (description is not null) panel.Children.Add(Text(description, true));
        }
        static void AddField(Panel panel, string label, Control field, string? description = null)
        {
            AutomationProperties.SetName(field, label);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            var copy = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            copy.Children.Add(Caption(label));
            if (description is not null) copy.Children.Add(Text(description, true));
            row.Children.Add(copy);
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            panel.Children.Add(row);
        }
        ComboBox Choice<T>(Panel panel, string label, T initial, T[] values, Action<T> change, string? description = null)
        {
            var control = new ComboBox { ItemsSource = values, SelectedIndex = Math.Max(0, Array.IndexOf(values, initial)), Width = 170, Height = 33 };
            control.SelectionChanged += (_, _) => { if (control.SelectedItem is T value) change(value); };
            AddField(panel, label, control, description);
            return control;
        }
        TextBox Input(string label, string value, Func<string, string?> read)
        {
            var box = new TextBox { Text = value, Height = 34, Padding = new Thickness(10, 0) };
            AutomationProperties.SetName(box, label);
            validators.Add(() => read(box.Text?.Trim() ?? ""));
            return box;
        }
        TextBox Number(string label, int current, int min, int max, Action<int> save) =>
            Input(label, current.ToString(), value =>
            {
                if (!int.TryParse(value, out int number) || number < min || number > max)
                    return $"{label} must be between {min} and {max}.";
                save(number);
                return null;
            });
        static Grid WithButton(Control field, Button button)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(field);
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
            return row;
        }

        var general = Page("Downloads", Glyph.Download, "Where new files will be saved.");
        general.Children.Add(Caption("Default download folder"));
        general.Children.Add(Text("Used unless you choose a different folder for a download.", true));
        var folder = Input("Default download folder", draft.DefaultFolder, value =>
        {
            if (!PathSafety.TryGetFullPath(value, out string full, out string error)) return error;
            draft.DefaultFolder = full;
            return null;
        });
        general.Children.Add(WithButton(folder, WithIcon(AsyncButton("Browse…", async () =>
        {
            if (await ChooseFolder(this, "Default download folder", folder.Text) is { } picked) folder.Text = picked;
        }), Glyph.Folder)));
        Section(general);
        Check(general, "Create category subfolders", draft.CategoryFolders, value => draft.CategoryFolders = value);
        general.Children.Add(Text("Organize future files into Music, Video, Archives and other folders.", true));
        Section(general, "Name new files", "{name} adds the title. {host} adds the site. Leave blank to keep the original name.");
        TextBox template = Input("File name template", draft.FileNameTemplate, value =>
        {
            if (!FileNames.TryValidateTemplate(value, out string error)) return error;
            draft.FileNameTemplate = value;
            return null;
        });
        template.Watermark = "{name} - {host}";
        general.Children.Add(template);
        var templatePreview = Text("", true);
        general.Children.Add(templatePreview);
        void UpdateTemplatePreview()
        {
            string pattern = template.Text?.Trim() ?? "";
            templatePreview.Text = pattern.Length == 0 ? "Example: Coastal walk - media.example.mp4"
                : !FileNames.TryValidateTemplate(pattern, out string problem) ? problem
                : "Preview: " + FileNames.ApplyTemplate("Coastal walk.mp4", pattern, new Uri("https://media.example/"));
        }
        template.TextChanged += (_, _) => UpdateTemplatePreview();
        UpdateTemplatePreview();
        Section(general);
        Check(general, "Show completed downloads whose files are missing", draft.ShowMissingCompleted, value => draft.ShowMissingCompleted = value);
        general.Children.Add(Text("Paused and recoverable downloads are always shown.", true));
        Section(general, "Notifications");
        Check(general, "Notify when downloads finish or need attention", draft.NotifyOnFinish, value => draft.NotifyOnFinish = value);
        Check(general, "Play completion sound", draft.PlayCompletionSound, value => draft.PlayCompletionSound = value);
        general.Children.Add(Row(WithIcon(Button("Preview sound", DesktopPlatform.PlayCompletionSound), Glyph.Audio)));
        Check(general, "Request taskbar attention on completion", draft.FlashTaskbarOnCompletion, value => draft.FlashTaskbarOnCompletion = value);
        Check(general, "Offer to download links I copy", draft.WatchClipboard, value => draft.WatchClipboard = value);
        Check(general, "Close to the system tray when available", draft.CloseToTray, value => draft.CloseToTray = value);
        Section(general, "When the queue finishes");
        Check(general, "Open the latest download folder", draft.OpenFolderWhenQueueFinishes, value => draft.OpenFolderWhenQueueFinishes = value);
        Check(general, "Ask before putting the computer to sleep", draft.SleepWhenQueueFinishes, value => draft.SleepWhenQueueFinishes = value);
        Check(general, "Ask before shutting down the computer", draft.ShutdownWhenQueueFinishes, value => draft.ShutdownWhenQueueFinishes = value);
        general.Children.Add(Text("The prompt closes after 60 seconds or when new downloads start.", true));
        Section(general, "Download lists");
        general.Children.Add(Row(WithIcon(AsyncButton("Import list…", () => import(this)), Glyph.Folder),
            WithIcon(AsyncButton("Export list…", () => export(this)), Glyph.Clipboard)));

        var transfers = Page("Transfers", Glyph.Gauge, "How many downloads run at once, and how fast.");
        Choice(transfers, "Simultaneous downloads", draft.ConcurrentTransfers, Enumerable.Range(1, 16).ToArray(), value => draft.ConcurrentTransfers = value);
        Section(transfers);
        bool capEnabled = draft.GlobalRateLimitKbs > 0;
        var globalCap = Input("Combined limit", (capEnabled ? draft.GlobalRateLimitKbs : 1024).ToString(), value =>
        {
            if (!capEnabled) { draft.GlobalRateLimitKbs = 0; return null; }
            if (!int.TryParse(value, out int rate) || rate is < 1 or > 10_000_000)
                return "Combined limit must be between 1 and 10,000,000 KB/s.";
            draft.GlobalRateLimitKbs = rate;
            return null;
        });
        // A disabled limit has no value to validate.
        var capRow = Row(globalCap, Text("KB/s"));
        var cap = new CheckBox { Content = "Enable global speed limit", IsChecked = capEnabled };
        cap.IsCheckedChanged += (_, _) => { capEnabled = cap.IsChecked == true; capRow.IsVisible = capEnabled; };
        capRow.IsVisible = capEnabled;
        globalCap.Width = 143;
        transfers.Children.Add(cap);
        transfers.Children.Add(Text("Maximum combined speed across all active downloads.", true));
        transfers.Children.Add(capRow);
        Section(transfers);
        var transferCap = Number("Default transfer cap", draft.PerTransferRateLimitKbs, 0, 10_000_000,
            value => draft.PerTransferRateLimitKbs = value);
        transferCap.Width = 143;
        AddField(transfers, "Default limit per download", transferCap, "KB/s. Use 0 for unlimited.");
        Section(transfers, "Bandwidth presets", "Shown in the download’s right-click Bandwidth menu.");
        var presets = new StackPanel { Spacing = 7 };
        var presetInputs = new List<(TextBox Value, ComboBox Units)>();
        var addPreset = WithIcon(new Button { Content = "Add preset" }, Glyph.Plus);
        addPreset.Click += (_, _) => AddPreset(2048);
        void AddPreset(int rate)
        {
            if (presetInputs.Count >= 8) return;
            var value = new TextBox { Text = rate.ToString(), Width = 108, Height = 32 };
            AutomationProperties.SetName(value, "Bandwidth preset");
            var units = new ComboBox { ItemsSource = new[] { "KB/s", "MB/s" }, SelectedIndex = 0, Width = 90, Height = 32 };
            AutomationProperties.SetName(units, "Bandwidth unit");
            StackPanel? row = null;
            var remove = WithIcon(Button("Remove", () =>
            {
                presetInputs.Remove((value, units));
                presets.Children.Remove(row!);
                addPreset.IsEnabled = true;
            }), Glyph.Trash);
            row = Row(value, units, remove);
            presetInputs.Add((value, units));
            presets.Children.Add(row);
            addPreset.IsEnabled = presetInputs.Count < 8;
        }
        foreach (int rate in draft.BandwidthPresetsKbs.Take(8)) AddPreset(rate);
        transfers.Children.Add(presets);
        transfers.Children.Add(Row(addPreset));
        validators.Add(() =>
        {
            var values = new List<int>(presetInputs.Count);
            foreach (var (value, units) in presetInputs)
            {
                if (!decimal.TryParse(value.Text, out decimal rate) || rate <= 0 || rate > 10_000_000)
                    return "Enter a positive bandwidth preset.";
                decimal kb = rate * (units.SelectedIndex == 1 ? 1000 : 1);
                if (kb is < 1 or > 10_000_000 || kb != decimal.Truncate(kb))
                    return "Each preset must resolve to a whole number from 1 to 10,000,000 KB/s.";
                if (values.Contains((int)kb)) return "Bandwidth presets must be unique.";
                values.Add((int)kb);
            }
            draft.BandwidthPresetsKbs = values;
            return null;
        });

        var network = Page("Network", Glyph.Link, "Connections, schedule and privacy.");
        Choice(network, "Connections per download", draft.MaxConnectionsPerJob, Enumerable.Range(1, 8).ToArray(),
            value => draft.MaxConnectionsPerJob = value, "Downloads use parts when supported.");
        Section(network);
        var schedule = new CheckBox { Content = "Only download between set hours", IsChecked = draft.ScheduleEnabled };
        network.Children.Add(schedule);
        network.Children.Add(Text("Downloads wait outside these hours. Active downloads pause.", true));
        TextBox TimeField(string label, string initial, Action<string> save)
        {
            var field = Input(label, initial, value =>
            {
                if (!draft.ScheduleEnabled) return null;
                if (!TimeOnly.TryParse(value, out var time)) return $"Enter a valid {label.ToLowerInvariant()}.";
                save(time.ToString("HH:mm"));
                return null;
            });
            field.Width = 90;
            return field;
        }
        var times = Row(TimeField("Start time", draft.ScheduleStart, value => draft.ScheduleStart = value),
            Text("to", true), TimeField("End time", draft.ScheduleEnd, value => draft.ScheduleEnd = value), Text("24-hour time", true));
        times.IsVisible = draft.ScheduleEnabled;
        schedule.IsCheckedChanged += (_, _) => times.IsVisible = draft.ScheduleEnabled = schedule.IsChecked == true;
        network.Children.Add(times);
        Section(network);
        var proxyAddress = Input("Custom proxy address", draft.ProxyAddress, value =>
        {
            if (draft.ProxyMode == "Custom" && !UrlPolicy.TryParse(value, out _, out string error)) return error;
            draft.ProxyAddress = value;
            return null;
        });
        proxyAddress.Watermark = "http://proxy.example:8080";
        proxyAddress.IsVisible = draft.ProxyMode == "Custom";
        Choice(network, "Proxy", draft.ProxyMode, ["Direct", "System", "Custom"], value =>
        {
            draft.ProxyMode = value;
            proxyAddress.IsVisible = value == "Custom";
        }, "Direct is fine for most connections.");
        network.Children.Add(proxyAddress);
        Section(network);
        Check(network, "Allow direct file downloads from local devices", draft.AllowPrivateNetworks, value => draft.AllowPrivateNetworks = value);
        network.Children.Add(Text("For files on your home network, such as a NAS. Restart required.", true));
        Check(network, "Keep the computer awake during active downloads", draft.PreventSleep, value => draft.PreventSleep = value);
        Check(network, "Pause on metered or unknown networks", draft.PauseOnMeteredNetwork, value => draft.PauseOnMeteredNetwork = value);
        Check(network, "Adaptive HTTP/2 (experimental)", draft.EnableAdaptiveHttp2, value => draft.EnableAdaptiveHttp2 = value);

        var appearance = Page("Appearance", Glyph.Leaf);
        Choice(appearance, "Color theme", draft.Theme, Enum.GetValues<ThemeChoice>(), value => draft.Theme = value);
        Section(appearance);
        Choice(appearance, "Download row height", draft.Density, Enum.GetValues<Density>(), value => draft.Density = value);
        Section(appearance);
        Choice(appearance, "Motion", draft.Motion, Enum.GetValues<MotionChoice>(), value => draft.Motion = value);
        Section(appearance);
        Check(appearance, "Botanical illustrations", draft.Botanical, value => draft.Botanical = value);
        appearance.Children.Add(Text("Illustrated headers, watercolor scenery, and a warm palette.", true));

        var browser = Page("Browser", Glyph.Shield, "Connect VESPER to your browser and choose how downloads are handed off.");
        browser.Children.Add(Caption("Browser extension"));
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
            WithIcon(connect, Glyph.Link);
            connect.IsVisible = NativeHostSetup.HostPresent
                && current is not (NativeHostRegistrationStatus.Unknown or NativeHostRegistrationStatus.Registered);
            disconnect.IsVisible = NativeHostSetup.HostPresent && current == NativeHostRegistrationStatus.Registered;
        }
        RefreshRegistration();
        browser.Children.Add(registration);
        var openExtension = WithIcon(Button("Open extension files", () => TryOpen(NativeHostSetup.ExtensionFolder)), Glyph.Folder);
        openExtension.IsEnabled = NativeHostSetup.ExtensionPresent;
        browser.Children.Add(Row(openExtension, connect, WithIcon(disconnect, Glyph.Close)));
        browser.Children.Add(Text("Enable Developer mode in your Chromium browser's extensions page, then choose Load unpacked and select the extension folder.", true));

        Section(browser);
        Choice(browser, "When the browser sends a download", draft.BrowserAction, Enum.GetValues<BrowserAction>(),
            value => draft.BrowserAction = value, "Ask lets you review each download before accepting it.");
        browser.Children.Add(Row(WithIcon(Button("Site rules…", () => openPages["Site rules"]()), Glyph.Layers)));

        var rules = Page("Site rules", Glyph.Layers, "Choose a folder for a site, prefer audio, or keep its downloads in your browser.");
        var ruleDraft = new List<SiteRule>(draft.SiteRules);
        var ruleList = new ListBox { Height = 125, Name = "siteRuleList", Classes = { "settings-list" } };
        AutomationProperties.SetName(ruleList, "Saved rules");
        rules.Children.Add(Caption("Saved rules"));
        rules.Children.Add(ruleList);
        var host = new TextBox { Watermark = "www.example.com", Height = 34 };
        AutomationProperties.SetName(host, "Website host");
        var destination = new TextBox { Watermark = "Optional download folder", Height = 34 };
        AutomationProperties.SetName(destination, "Website download folder");
        var audio = new CheckBox { Content = "Prefer audio-only media" };
        var browserOnly = new CheckBox { Content = "Keep automatic downloads in the browser" };
        var error = Text("", true);
        int editingRule = -1;
        bool changingRuleSelection = false;
        var saveRule = new Button { Content = "Add rule", Classes = { "primary" } };
        var removeRule = WithIcon(new Button { Content = "Remove rule" }, Glyph.Trash);
        saveRule.Click += (_, _) => SaveRule();
        removeRule.Click += (_, _) =>
        {
            int index = ruleList.SelectedIndex;
            if (index < 0) return;
            ruleDraft.RemoveAt(index);
            RefreshRules(-1);
        };
        void RefreshRules(int selected)
        {
            changingRuleSelection = true;
            ruleList.ItemsSource = ruleDraft.Select(rule => rule.Host +
                (rule.AlwaysAudio ? "  ·  Audio" : "") + (rule.NeverCapture ? "  ·  Keep in browser" : "") +
                (rule.Folder is { } path ? "  ·  " + path : "")).ToArray();
            ruleList.SelectedIndex = selected;
            changingRuleSelection = false;
            LoadRule();
        }
        void LoadRule()
        {
            editingRule = ruleList.SelectedIndex;
            SiteRule? rule = editingRule >= 0 ? ruleDraft[editingRule] : null;
            host.Text = rule?.Host;
            destination.Text = rule?.Folder;
            audio.IsChecked = rule?.AlwaysAudio ?? false;
            browserOnly.IsChecked = rule?.NeverCapture ?? false;
            saveRule.Content = rule is null ? "Add rule" : "Update rule";
            WithIcon(saveRule, rule is null ? Glyph.Plus : Glyph.Check);
            removeRule.IsEnabled = rule is not null;
            error.Text = "";
        }
        bool SaveRule()
        {
            if (!SiteRule.TryNormalizeHost(host.Text, out string normalized))
            { error.Text = "Enter an exact host name."; return false; }
            string? path = null;
            if (!string.IsNullOrWhiteSpace(destination.Text) && !PathSafety.TryGetFullPath(destination.Text, out path, out string problem))
            { error.Text = problem; return false; }
            if (path is null && audio.IsChecked != true && browserOnly.IsChecked != true)
            { error.Text = "Choose at least one setting for this host."; return false; }
            int index = ruleList.SelectedIndex;
            int duplicate = ruleDraft.FindIndex(rule => rule.Host == normalized);
            if (index < 0 && duplicate < 0 && ruleDraft.Count >= 100)
            { error.Text = "Up to 100 rules can be saved."; return false; }
            if (index >= 0) ruleDraft.RemoveAt(index);
            ruleDraft.RemoveAll(rule => rule.Host == normalized);
            ruleDraft.Add(new SiteRule { Host = normalized, Folder = path, AlwaysAudio = audio.IsChecked == true, NeverCapture = browserOnly.IsChecked == true });
            RefreshRules(ruleDraft.Count - 1);
            return true;
        }
        bool RuleEdited()
        {
            SiteRule? rule = editingRule >= 0 ? ruleDraft[editingRule] : null;
            return !string.Equals(host.Text ?? "", rule?.Host ?? "", StringComparison.Ordinal)
                || !string.Equals(destination.Text ?? "", rule?.Folder ?? "", StringComparison.Ordinal)
                || (audio.IsChecked == true) != (rule?.AlwaysAudio ?? false)
                || (browserOnly.IsChecked == true) != (rule?.NeverCapture ?? false);
        }
        ruleList.SelectionChanged += (_, _) =>
        {
            if (changingRuleSelection) return;
            if (RuleEdited())
            {
                changingRuleSelection = true;
                ruleList.SelectedIndex = editingRule;
                changingRuleSelection = false;
                error.Text = "Save the rule before choosing a different one.";
                return;
            }
            LoadRule();
        };
        RefreshRules(-1);
        rules.Children.Add(Caption("Website name"));
        rules.Children.Add(host);
        rules.Children.Add(audio);
        rules.Children.Add(browserOnly);
        rules.Children.Add(Caption("Default folder for this site"));
        rules.Children.Add(WithButton(destination, WithIcon(AsyncButton("Browse…", async () =>
        {
            if (await ChooseFolder(this, "Site download folder", destination.Text) is { } path) destination.Text = path;
        }), Glyph.Folder)));
        rules.Children.Add(Row(saveRule, removeRule, WithIcon(Button("New rule", () => RefreshRules(-1)), Glyph.Plus)));
        rules.Children.Add(Text("Use the exact host from the address bar. www.example.com and example.com have separate rules.", true));
        rules.Children.Add(error);

        var support = Page("About", Glyph.Info, "DarkOrbitWeaver · ko-fi.com/darkorbitweaver");
        string version = Vesper.Shared.BuildInfo.Version(typeof(SettingsDialog).Assembly);
        support.Children.Add(Caption("VESPER " + version));
        var checkUpdates = WithIcon(AsyncButton("Check for updates", async () =>
        {
            try
            {
                var release = await ReleaseCheck.LatestAsync(EngineHost.MediaNetwork());
                if (await Confirm(this, "VESPER updates", $"Latest release {release.Tag}. This build is {version}.", "Open release page"))
                    TryOpen(release.Url);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { await Message(this, "VESPER updates", ex.Message); }
        }), Glyph.Refresh);
        support.Children.Add(Row(WithIcon(Button("VESPER on GitHub", () => TryOpen("https://github.com/DarkOrbitWeaver/VESPER")), Glyph.Link), checkUpdates));
        Section(support, "Diagnostics", "Export system details and a redacted event log. Review filenames before sharing.");
        var exportDiagnostics = WithIcon(AsyncButton("Export diagnostics bundle", async () =>
        {
            try
            {
                if (await SaveFile(this, "Export support bundle", "vesper-support.zip", "zip") is { } path)
                    await Task.Run(() => Diagnostics.ExportBundle(engine, path, version));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Message(this, "Support bundle", ex.Message); }
        }), Glyph.Download);
        support.Children.Add(Row(exportDiagnostics, WithIcon(Button("Open data folder", () => TryOpen(EngineHost.DataDirectory)), Glyph.Folder)));
        void TryOpen(string path)
        {
            try { DesktopPlatform.OpenPath(path); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { status.Text = ex.Message; }
        }

        Button cancel = CancelButton();
        cancel.MinWidth = 87;
        Footer.Children.Add(cancel);
        var save = Button("Save settings", () =>
        {
            foreach (var validate in validators)
                if (validate() is { } error) { status.Text = error; return; }
            if (RuleEdited() && !SaveRule())
            {
                openPages["Site rules"]();
                return;
            }
            draft.SiteRules = SiteRule.Normalize(ruleDraft);
            Close(draft);
        }, true);
        save.IsDefault = true;
        save.MinWidth = 125;
        Footer.Children.Add(save);
    }
}
