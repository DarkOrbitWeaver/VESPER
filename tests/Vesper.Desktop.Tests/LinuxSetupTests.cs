using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using VESPER;

namespace Vesper.Desktop.Tests;

public sealed class LinuxSetupTests
{
    [AvaloniaFact]
    public async Task Graphical_setup_installs_the_app_and_shows_the_installed_extension_folder()
    {
        if (!OperatingSystem.IsLinux()) return;
        string root = Directory.CreateTempSubdirectory("vesper-setup-").FullName;
        string dataHome = Path.Combine(root, "User data");
        string package = MakePackage(root);
        try
        {
            var preferences = new VesperPreferences { Motion = MotionChoice.Off };
            App.ApplyAppearance(preferences);
            var window = new LinuxSetupWindow(preferences, () => { }, package, dataHome);
            window.Show();
            try
            {
                Assert.Single(window.GetVisualDescendants().OfType<CheckBox>()).IsChecked = false;
                var install = Assert.Single(window.Footer.Children.OfType<Button>(),
                    button => AutomationProperties.GetName(button) == "Install VESPER");
                install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string folder = LinuxInstall.AppDirectory(dataHome);
                for (int attempt = 0; attempt < 200 && install.IsVisible && install.IsEnabled == false; attempt++)
                    await Task.Delay(10);
                Assert.False(install.IsVisible);
                var extension = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                    view => AutomationProperties.GetName(view) == "Installed extension folder");
                Assert.Equal(Path.Combine(folder, "extension"), extension.Text);
                Assert.True(File.Exists(Path.Combine(folder, "extension", "background.js")));
                Assert.True(File.GetUnixFileMode(Path.Combine(folder, "VESPER")).HasFlag(UnixFileMode.UserExecute));
                string launcher = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(dataHome, "applications"))));
                Assert.Contains($"Exec=\"{Path.Combine(folder, "VESPER")}\"", launcher);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Updates_keep_user_data_and_setup_refuses_to_replace_an_unowned_directory()
    {
        if (!OperatingSystem.IsLinux()) return;
        string root = Directory.CreateTempSubdirectory("vesper-setup-update-").FullName;
        try
        {
            string dataHome = Path.Combine(root, "data");
            string folder = LinuxInstall.AppDirectory(dataHome);
            string package = MakePackage(root);
            Directory.CreateDirectory(folder);
            var testFile = Path.Combine(folder, "keep-me");
            File.WriteAllText(testFile, "user file");
            IOException? failure = null;
            try { LinuxInstall.Install(package, dataHome, CancellationToken.None); }
            catch (IOException ex) { failure = ex; }
            Assert.NotNull(failure);
            Assert.Equal("user file", File.ReadAllText(testFile));

            Directory.Delete(folder, recursive: true);
            LinuxInstall.Install(package, dataHome, CancellationToken.None);
            string settings = Path.Combine(dataHome, "settings.json");
            File.WriteAllText(settings, "saved settings");
            File.WriteAllText(Path.Combine(package, "extension", "background.js"), "updated worker");
            LinuxInstall.Install(package, dataHome, CancellationToken.None);
            Assert.Equal("saved settings", File.ReadAllText(settings));
            Assert.Equal("updated worker", File.ReadAllText(Path.Combine(folder, "extension", "background.js")));
            Assert.False(Directory.Exists(folder + ".previous"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static string MakePackage(string root)
    {
        string package = Path.Combine(root, "package");
        string extension = Path.Combine(package, "extension");
        Directory.CreateDirectory(extension);
        File.WriteAllText(Path.Combine(extension, "manifest.json"), """{"background":{"service_worker":"background.js"}}""");
        File.WriteAllText(Path.Combine(extension, "background.js"), "worker");
        foreach (string name in new[] { "VESPER", "vesper-host", "libSkiaSharp.so", "libHarfBuzzSharp.so", "libe_sqlite3.so", "vesper.png", "LICENSE" })
            File.WriteAllText(Path.Combine(package, name), name);
        File.SetUnixFileMode(Path.Combine(package, "VESPER"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return package;
    }
}
