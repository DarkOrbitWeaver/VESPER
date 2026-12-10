using Vesper.MediaResolver.Utilities;
using Xunit;

namespace Vesper.MediaResolver.Tests;

public sealed class HtmlSelectionTests
{
    private static bool Keep(string name, bool closing) =>
        name is "video" or "source" or "title";

    [Fact]
    public void Filter_still_consumes_quoted_attributes_and_skips_raw_text()
    {
        const string html = """
            <main data-text="<video src='not-real'>"><!-- <video src='comment'> -->
            <style> .x { content: '<video src="not-real">'; } </style>
            <textarea><video src="also-not-real"></textarea>
            <TITLE>Tracked &amp; original</TITLE>
            <VIDEO><SOURCE SRC="movie.mp4?a=1&amp;b=2" src="wrong.mp4"></VIDEO>
            </main>
            """;
        var expected = HtmlScanner.Scan(html).Where(t => Keep(t.Name, t.IsClosing)).ToArray();
        var actual = HtmlScanner.ScanSelected(html, Keep).ToArray();

        Assert.Equal(4, actual.Length);
        Assert.Equal(expected.Select(t => (t.Name, t.IsClosing, t.Body)),
            actual.Select(t => (t.Name, t.IsClosing, t.Body)));
        Assert.Equal("movie.mp4?a=1&b=2", actual[2].Attr("src"));
        Assert.True(actual[3].IsClosing);
    }

    [Fact]
    public void Ignored_source_tags_still_count_toward_the_original_scan_limit()
    {
        const string html = "<a href='x'></a><aside></aside><video src='movie.mp4'>";
        Assert.Empty(HtmlScanner.ScanSelected(html, Keep, maxTags: 4));
        Assert.Single(HtmlScanner.ScanSelected(html, Keep, maxTags: 5));
    }

    [Fact]
    public void Ignored_tags_do_not_allocate_attributes_or_copy_style_bodies()
    {
        string html = string.Concat(Enumerable.Repeat("<article data-q='a&amp;b' class='panel'></article>", 2048))
            + "<style>" + new string('x', 64 * 1024) + "</style><video src='movie.mp4'>";
        _ = HtmlScanner.Scan(html).Count();
        _ = HtmlScanner.ScanSelected(html, Keep).Count();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int all = HtmlScanner.Scan(html).Count();
        long unfilteredBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        int selected = HtmlScanner.ScanSelected(html, Keep).Count();
        long filteredBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(4098, all);
        Assert.Equal(1, selected);
        Assert.True(filteredBytes * 2 < unfilteredBytes,
            $"Selective scan allocated {filteredBytes:N0} B vs {unfilteredBytes:N0} B unfiltered.");
    }
}
