using System.Diagnostics;
using VESPER;
using Vesper.Engine;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Xunit.Abstractions;

namespace Vesper.Tests;

public class SelectedHlsTrackTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, "av", true)]
    [InlineData(true, "audio", false)]
    [InlineData(false, "audio", true)]
    [InlineData(false, "av", false)]
    public async Task SelectionSurvivesHandoffAndActualSamplesDecidePublication(bool wantVideo, string fixture, bool publish)
    {
        const string path = "/hls/contract/playlist";
        var rep = new MediaRepresentation { Id = "primary", Protocol = StreamProtocol.Hls, Url = new("https://media.example" + path),
            Container = wantVideo ? "mp4" : "m4a", VideoCodec = wantVideo ? "h264" : null, AudioCodec = "aac",
            Content = wantVideo ? StreamContent.VideoAndAudio : StreamContent.AudioOnly, Height = wantVideo ? 360 : null };
        var item = new MediaItem { Provider = "fixture", Title = "Program", Kind = wantVideo ? MediaKind.Video : MediaKind.Audio,
            SourceUrl = new("https://media.example/program"), Representations = [rep], Duration = TimeSpan.FromSeconds(1) };
        var planned = MediaTransferBridge.Prepare(item, wantVideo ? FormatPreferences.BestQuality : FormatPreferences.AudioOnly);
        MediaDownloadChoice choice = Assert.IsType<MediaDownloadChoice>(planned.Choice);
        Assert.Equal(JobKind.Hls, choice.Kind);
        await using var server = new FaultServer(); await server.StartAsync();
        byte[] bytes(string suffix) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", fixture + suffix));
        byte[] init = bytes("-init.mp4"), part = bytes("-1.m4s");
        server.HlsPlaylists[path] = "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init\"\n#EXTINF:1,\npart\n#EXT-X-ENDLIST\n";
        server.HlsFiles["/hls/contract/init"] = init; server.HlsFiles["/hls/contract/part"] = part;
        using var h = new Harness();
        var sw = Stopwatch.StartNew();
        var added = h.Engine.Add(new AddRequest(server.Url(new Uri(choice.Url).AbsolutePath), FileName: choice.FileName,
            Kind: choice.Kind, MediaFormatId: choice.FormatId, MediaProvider: choice.Provider, MediaPlanJson: choice.MediaPlanJson));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId, j => j.State == JobState.Completed || JobStates.NeedsUser(j.State));
        log.WriteLine($"wantVideo={wantVideo}, fixture={fixture}, state={done.State}, ms={sw.Elapsed.TotalMilliseconds:F1}, bytes={done.CommittedBytes}, HTTP={server.Requests.Sum(pair => pair.Value.Count)}");
        if (!publish)
        {
            Assert.Equal(JobState.NeedsAttention, done.State);
            Assert.Equal("invalid-container", done.Reason);
            Assert.Null(done.FinalPath);
            return;
        }
        Assert.Equal(JobState.Completed, done.State);
        byte[] file = await File.ReadAllBytesAsync(done.FinalPath!);
        Assert.Equal(init.Concat(part), file);
        var tracks = MediaMerger.Demux(new MemoryStream(file), file.Length, default);
        Assert.All(tracks, t => Assert.NotEmpty(t.Samples));
        Assert.Equal(wantVideo, tracks.Any(t => t.Kind == TrackKind.Video));
        Assert.Contains(tracks, t => t.Kind == TrackKind.Audio);
        log.WriteLine($"sha256={Payloads.Sha256(file)}; " + string.Join(",", tracks.Select(t => $"{t.Kind}:{t.Samples.Count}")));
    }
    private static byte[] Media(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", name));
    private const string Playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init\"\n#EXTINF:1,\npart\n";
    private const string Muxed = """{"Version":1,"Tracks":"av"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveOpaqueManifestFromLinkedPageThenPublishOnlyTheSelectedProgram(bool replaceAfterLookup)
    {
        await using var server = new FaultServer(); await server.StartAsync();
        const string origin = "http://fixture.example", page = origin + "/program";
        string html = $$$"""<script type="application/ld+json">{"@context":"https://schema.org","@graph":[{"@type":"VideoObject","@id":"#ad","contentUrl":"/wrong.mp4"},{"@type":"WebPage","@id":"{{{page}}}","mainEntity":{"@id":"#selected"}},{"@type":"VideoObject","@id":"#selected","contentUrl":"/hls/p/list","encodingFormat":"application/vnd.apple.mpegurl"}]}</script>""";
        server.Extra["/program"] = System.Text.Encoding.UTF8.GetBytes(html);
        server.ExtraContentTypes["/program"] = "text/html";
        server.HlsPlaylists["/hls/p/list"] = Playlist + "#EXT-X-ENDLIST\n";
        server.HlsFiles["/hls/p/init"] = Media("av-init.mp4"); server.HlsFiles["/hls/p/part"] = Media("av-1.m4s");
        // The production planner correctly refuses loopback candidates. Give
        // the test origin its own socket mapping; never relax planner policy.
        using var resolver = new DefaultMediaResolver(handler:new SocketsHttpHandler {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ConnectCallback = async (ctx, ct) => {
                Assert.Equal("fixture.example", ctx.DnsEndPoint.Host);
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                try {
                    await socket.ConnectAsync(System.Net.IPAddress.Loopback, new Uri(server.BaseUrl).Port, ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket:true);
                } catch { socket.Dispose(); throw; }
            }
        });
        var result = await resolver.ResolveAsync(new() { Url = new(page) }, default);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var planned = MediaTransferBridge.Prepare(result.Item!, FormatPreferences.BestQuality);
        Assert.True(planned.Choice is not null, planned.Error + " " + string.Join(";",result.Item!.Representations.Select(r=>$"{r.Protocol} {r.Content} {r.Container} {r.VideoCodec}/{r.AudioCodec}")));
        var choice = planned.Choice;
        Assert.Equal(origin + "/hls/p/list", choice.Url);
        if (replaceAfterLookup) { server.HlsFiles["/hls/p/init"] = Media("audio-init.mp4"); server.HlsFiles["/hls/p/part"] = Media("audio-1.m4s"); }
        using var h = new Harness();
        var id = h.Engine.Add(new AddRequest(server.Url(new Uri(choice.Url).PathAndQuery), FileName: choice.FileName, Kind: choice.Kind,
            OriginalPageUrl: page, MediaProvider: choice.Provider, MediaFormatId: choice.FormatId, MediaPlanJson: choice.MediaPlanJson)).JobId;
        var done = await h.WaitAsync(id, j => j.State == JobState.Completed || JobStates.NeedsUser(j.State));
        log.WriteLine($"changed={replaceAfterLookup}, resolver HTTP={resolver.NetworkRequestCount}, combined HTTP={server.Requests.Sum(e=>e.Value.Count)}, state={done.State}");
        Assert.Equal(0, server.Hits("/wrong.mp4"));
        if (replaceAfterLookup) { Assert.Equal("invalid-container", done.Reason); Assert.Null(done.FinalPath); }
        else Assert.Equal(Media("av-init.mp4").Concat(Media("av-1.m4s")), await File.ReadAllBytesAsync(done.FinalPath!));
    }

    [Theory]
    [InlineData("av", false, true)]
    [InlineData("audio", false, false)]
    [InlineData("audio", true, false)]
    public async Task LiveStopRechecksTrackSamplesIncludingAfterRestart(string fixture, bool restart, bool publish)
    {
        await using var server = new FaultServer(); await server.StartAsync();
        server.HlsPlaylists["/hls/l/list"] = Playlist;
        server.HlsFiles["/hls/l/init"] = Media(fixture + "-init.mp4"); server.HlsFiles["/hls/l/part"] = Media(fixture + "-1.m4s");
        using var h = new Harness();
        var id = h.Engine.Add(new AddRequest(server.Url("/hls/l/list"), FileName:"live", Kind:JobKind.Hls, MediaProvider:"fixture", MediaPlanJson:Muxed)).JobId;
        await h.WaitAsync(id, j=>j.IsLiveRecording && j.CommittedBytes>0 || JobStates.NeedsUser(j.State));
        if (restart) { h.Engine.Pause(id); await h.WaitForStateAsync(id, JobState.Paused); h.Restart(); }
        Assert.True(h.Engine.StopAndKeepLive(id));
        var done = await h.WaitAsync(id,j=>j.State==JobState.Completed || j.State==JobState.NeedsAttention);
        Assert.Equal(publish, done.State == JobState.Completed);
        Assert.Equal(publish ? "live-stopped" : "invalid-container", done.Reason);
        Assert.Equal(1, server.Hits("/hls/l/part"));
    }

    [Theory]
    [InlineData("mp4", "av", true)]
    [InlineData("mp4", "audio", false)]
    [InlineData("mp4", "silent", false)]
    [InlineData("ts", "transport", true)]
    [InlineData("ts", "av", false)]
    public async Task MuxedContractSurvivesHttpReplacementAndRestart(string ext, string fixture, bool publish)
    {
        await using var server = new FaultServer(); await server.StartAsync();
        using var h = new Harness();
        const string old = "/hls/expired/list", path = "/replacement";
        server.HlsPlaylists[old] = "not a playlist";
        string name = "matched." + ext;
        var id = h.Engine.Add(new AddRequest(server.Url(old), FileName:name, Kind:JobKind.Hls, MediaProvider:"fixture",
            MediaId:"one", MediaFormatId:"av", MediaQuality:"original", MediaPlanJson:Muxed)).JobId;
        await h.WaitForStateAsync(id, JobState.NeedsAttention);
        h.Engine.Options.MaxConcurrentJobs = 0; h.Engine.SettingsChanged();
        byte[] bytes = fixture switch { "transport" => Media("ts-0.ts"), "silent" => Media("video-only.mp4"), _ => [..Media(fixture+"-init.mp4"),..Media(fixture+"-1.m4s")] };
        server.Extra[path] = bytes; server.ExtraContentTypes[path] = ext == "ts" ? "video/mp2t" : "video/mp4";
        var source = new ResolvedMediaSource("fixture", "one", "av", server.Url(path));
        var changed = await h.Engine.SwitchMediaAcquisitionAsync(id, new(source, JobKind.Http, name, "original", ExactSize:bytes.Length), server.Url(old));
        Assert.True(changed.Accepted, changed.Message);
        h.Restart(); h.Engine.Options.MaxConcurrentJobs = 2; h.Engine.SettingsChanged();
        var done = await h.WaitAsync(id,j=>j.State==JobState.Completed || j.State==JobState.NeedsAttention);
        Assert.Equal(JobKind.Http, done.Kind);
        if (publish) { Assert.Equal(JobState.Completed,done.State); Assert.Equal(bytes, await File.ReadAllBytesAsync(done.FinalPath!)); }
        else { Assert.Equal("media-validation",done.Reason); Assert.Null(done.FinalPath); }
    }
}
