using Vesper.Engine;

namespace Vesper.Tests;

public class HlsSelectionPolicyTests
{
    [Theory]
    [InlineData(null,false,false,false,false)]
    [InlineData(null,true,true,false,false)]
    [InlineData("{\"StartSeconds\":0,\"EndSeconds\":10,\"Version\":1}",true,true,false,true)]
    [InlineData("{\"Tracks\":\"av\",\"Version\":1}",true,true,true,false)]
    [InlineData("{\"StartSeconds\":0,\"EndSeconds\":10,\"Tracks\":\"a\",\"Version\":1}",true,true,false,true)]
    [InlineData("{\"Tracks\":\"v\",\"Version\":1}",true,false,true,false)]
    public void ParsesSavedAndNewSelections(string? json,bool discovered,bool audio,bool video,bool clip)
    {
        Assert.True(HlsTrackPlan.TryRead(json,discovered,out var plan));
        Assert.Equal((audio,video,clip),(plan.RequireAudio,plan.RequireVideo,plan.Range != null));
        Assert.Equal(json?.Contains("\"a\"") == true,plan.AudioOnly);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Tracks\":\"x\",\"Version\":1}")]
    [InlineData("{\"Tracks\":\"a\",\"Version\":2}")]
    [InlineData("{\"Tracks\":\"a\",\"Version\":1,\"Version\":1}")]
    [InlineData("{\"tracks\":\"a\",\"StartSeconds\":0,\"EndSeconds\":1}")]
    [InlineData("{\"Tracks\":\"a\",\"Version\":1,\"EndSeconds\":1}")]
    [InlineData("{\"Tracks\":\"a\",\"Version\":1,\"StartSeconds\":3,\"EndSeconds\":1}")]
    public void MalformedSelectionCannotBecomeAnUntypedJob(string json) => Assert.False(HlsTrackPlan.TryRead(json,true,out _));
}
