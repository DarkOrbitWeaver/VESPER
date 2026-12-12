namespace Vesper.Setup;

// Advertise capabilities, never write UserChoice or replace another app's
// default. Windows Settings and Open With let the owner choose VESPER.
internal static class TorrentAssociations
{
    private const string Classes = @"Software\Classes\";
    private const string Capabilities = @"Software\VESPER\Capabilities";
    internal const string TorrentId = "VESPER.Torrent";
    internal const string MagnetId = "VESPER.Magnet";

    internal static (string Key, string Name, string Value)[] Entries(InstallPaths paths)
    {
        string command = $"\"{paths.Executable}\" --open-torrent \"%1\"";
        string icon = $"\"{paths.Executable}\",0";
        string torrentIcon = $"\"{Path.Combine(paths.App, "Assets", "VESPER-Torrent.ico")}\",0";
        return
        [
            (Classes + TorrentId, "", "BitTorrent file"),
            (Classes + TorrentId + @"\DefaultIcon", "", torrentIcon),
            (Classes + TorrentId + @"\shell\open\command", "", command),
            (Classes + @".torrent\OpenWithProgids", TorrentId, ""),
            (Classes + MagnetId, "", "VESPER magnet link"),
            (Classes + MagnetId, "URL Protocol", ""),
            (Classes + MagnetId + @"\DefaultIcon", "", icon),
            (Classes + MagnetId + @"\shell\open\command", "", command),
            (Classes + @"Applications\VESPER.exe", "FriendlyAppName", "VESPER"),
            (Classes + @"Applications\VESPER.exe\shell\open\command", "", command),
            (Classes + @"Applications\VESPER.exe\SupportedTypes", ".torrent", ""),
            (Capabilities, "ApplicationName", "VESPER"),
            (Capabilities, "ApplicationDescription", "VESPER download manager"),
            (Capabilities, "ApplicationIcon", icon),
            (Capabilities + @"\FileAssociations", ".torrent", TorrentId),
            (Capabilities + @"\URLAssociations", "magnet", MagnetId),
            (@"Software\RegisteredApplications", "VESPER", Capabilities)
        ];
    }

    internal const int ValueCount = 17;
}
