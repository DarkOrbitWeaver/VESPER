using Vesper.Engine;

namespace Vesper.Tests;

public sealed class AdaptiveConnectionTests
{
    [Theory]
    [InlineData(1,24)]
    [InlineData(2,24)]
    [InlineData(3,16)]
    [InlineData(6,8)]
    [InlineData(8,6)]
    [InlineData(0,24)]
    public void Automatic_budget_scales_with_concurrent_jobs(int jobs, int expected)
        => Assert.Equal(expected, ConnectionAdvisor.AutomaticJobLimit(jobs));

    [Theory]
    [InlineData(24,24,1,0,24)]
    [InlineData(24,24,2,0,12)]
    [InlineData(24,24,3,0,8)]
    [InlineData(8,24,2,0,8)]
    [InlineData(24,24,1,24,4)]
    [InlineData(24,24,1,36,2)]
    [InlineData(1,24,1,48,1)]
    public void Admission_ceiling_honors_fair_share_and_array_pressure(int job, int host, int jobs, int mib, int expected)
        => Assert.Equal(expected, ConnectionAdvisor.ResourceCeiling(job, host, jobs, mib * 1024L * 1024));

    [Fact]
    public void Efficient_scaling_earns_bigger_probes_but_plateau_retires_them()
    {
        var advisor = new ConnectionAdvisor(24);
        TimeSpan t = TimeSpan.FromSeconds(1);
        int n = advisor.Recommend(1, 1_000_000, t, t);
        Assert.Equal(2, n);
        n = advisor.Recommend(n, 2_000_000, t, t);
        Assert.Equal(4, n);
        n = advisor.Recommend(n, 4_000_000, t, t);
        Assert.Equal(6, n);
        n = advisor.Recommend(n, 6_000_000, t, t);
        Assert.Equal(9, n);
        n = advisor.Recommend(n, 9_000_000, t, t);
        Assert.Equal(13, n);
        n = advisor.Recommend(n, 9_100_000, t, t);
        Assert.Equal(9, n);
        Assert.Equal(9, advisor.Recommend(n, 9_000_000, t, t));
    }

    [Fact]
    public void Explicit_probe_ceiling_prevents_spending_unavailable_slots()
    {
        var advisor = new ConnectionAdvisor(24);
        TimeSpan t = TimeSpan.FromSeconds(1);
        Assert.Equal(2, advisor.Recommend(1, 1_000_000, t, t, 3));
        Assert.Equal(3, advisor.Recommend(2, 2_000_000, t, t, 3));
        Assert.Equal(3, advisor.Recommend(3, 3_000_000, t, t, 3));
    }

    [Fact]
    public void Larger_probes_must_earn_their_extra_resources()
    {
        var advisor = new ConnectionAdvisor(24);
        TimeSpan t = TimeSpan.FromSeconds(1);
        Assert.Equal(2, advisor.Recommend(1, 1_000_000, t, t));
        Assert.Equal(4, advisor.Recommend(2, 2_000_000, t, t));
        // Eleven percent faster, but twice as many workers. Reject.
        Assert.Equal(2, advisor.Recommend(4, 2_220_000, t, t));
        Assert.Equal(12, advisor.OnThrottled(24));
    }
}
