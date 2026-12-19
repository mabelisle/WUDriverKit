using WUDriverKit.Platform;

namespace WUDriverKit.Tests;

public sealed class InstallHealthTests
{
    [Fact]
    public void Pending_restart_and_low_space_are_both_visible()
    {
        var health = InstallHealth.Read(() => 1024L * 1024 * 1024, k => k.EndsWith("RebootRequired", StringComparison.Ordinal));
        Assert.Contains("restart pending", health.Restart);
        Assert.Contains("Low", health.Space);
    }

    [Fact]
    public void Unreadable_checks_are_not_reported_as_clear()
    {
        var health = InstallHealth.Read(() => throw new IOException(), _ => throw new UnauthorizedAccessException());
        Assert.Contains("unknown", health.Space);
        Assert.Contains("unknown", health.Restart);
    }

    [Fact]
    public void A_positive_restart_marker_outweighs_an_unreadable_marker()
    {
        var health = InstallHealth.Read(() => 2L * 1024 * 1024 * 1024,
            key => key.EndsWith("RebootPending", StringComparison.Ordinal) ? throw new IOException() : true);
        Assert.Contains("restart pending", health.Restart);
        Assert.DoesNotContain("Low", health.Space);
    }

    [Fact]
    public void No_marker_is_not_a_guarantee()
    {
        var health = InstallHealth.Read(() => 10L * 1024 * 1024 * 1024, _ => false);
        Assert.Contains("No pending restart detected", health.Restart);
    }
}
