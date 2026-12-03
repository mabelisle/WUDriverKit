using WUDriverKit.Library;

namespace WUDriverKit.Tests;

public sealed class ScanDiffTests
{
    private static DeviceRecord Device(string id, string version = "1.0", string inf = "oem1.inf", int problem = 0) =>
        new() { InstanceId = id, Name = "Device " + id, DriverVersion = version, DriverInf = inf, ProblemCode = problem };

    [Fact]
    public void Reports_added_removed_and_changed_drivers()
    {
        var before = new[] { Device("A"), Device("B"), Device("C", "1.0") };
        var after = new[] { Device("A"), Device("C", "2.0"), Device("D") };

        var diff = ScanDiff.Between(before, after);

        Assert.Equal(["D"], diff.Added.Select(d => d.InstanceId));
        Assert.Equal(["B"], diff.Removed.Select(d => d.InstanceId));
        var (was, now) = Assert.Single(diff.DriverChanged);
        Assert.Equal("1.0", was.DriverVersion);
        Assert.Equal("2.0", now.DriverVersion);
    }

    [Fact]
    public void A_problem_code_appearing_counts_as_a_change()
    {
        var diff = ScanDiff.Between([Device("A")], [Device("A", problem: 28)]);
        Assert.Single(diff.DriverChanged);
    }

    [Fact]
    public void Identical_scans_describe_as_no_change()
    {
        var lines = ScanDiff.Describe([Device("A")], [Device("A")]).ToList();
        Assert.Equal("No device or driver changes since the previous scan.", Assert.Single(lines));
    }
}
