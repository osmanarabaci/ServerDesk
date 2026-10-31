using ServerDesk.Core.Health;

namespace ServerDesk.Core.Tests.Health;

public sealed class HealthScriptsTests
{
    private const string LinuxOutput = """
        @@uptime
        356012.53 1380000.11
        @@load
        0.42 0.37 0.30 2/431 12345
        @@stat1
        cpu  1000 0 500 8000 500 0 0 0 0 0
        @@stat2
        cpu  1150 0 550 8250 50 0 0 0 0 0
        @@mem
        MemTotal:        8000000 kB
        MemAvailable:    2000000 kB
        @@df
        Filesystem     1024-blocks     Used Available Capacity Mounted on
        /dev/sda1         51474912 47000000   4474912      92% /
        tmpfs              4000000        0   4000000       0% /dev/shm
        /dev/loop3           56832    56832         0     100% /snap/core/123
        /dev/sdb1        103081248 20000000  83081248      20% /var/lib/postgresql
        /dev/sda1         51474912 49000000   2474912      96% /etc/hosts
        """;

    [Fact]
    public void ParseLinux_ComputesUsage()
    {
        var reading = HealthScripts.ParseLinux(LinuxOutput.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.NotNull(reading);
        Assert.Equal(75, reading.Memory);
        Assert.Equal(92, reading.Disk);
        Assert.Equal("/", reading.DiskMount);
        Assert.Equal(0.42, reading.Load1);
        Assert.Equal(TimeSpan.FromSeconds(356012.53), reading.Uptime);
        Assert.InRange(reading.Cpu, 0, 100);
    }

    [Fact]
    public void ParseLinux_CpuFromTwoSamples()
    {
        var output = LinuxOutput
            .Replace("cpu  1150 0 550 8250 50 0 0 0 0 0", "cpu  1300 0 600 8500 600 0 0 0 0 0", StringComparison.Ordinal);

        // busy: (1300-1000)+(600-500)=400, idle: (8500+600)-(8000+500)=600 → 40 %
        Assert.Equal(40, HealthScripts.ParseLinux(output)!.Cpu);
    }

    [Theory]
    [InlineData("")]
    [InlineData("'sh' is not recognized as an internal or external command")]
    [InlineData("@@stat1\ncpu 1 2 3 4\n")]
    public void ParseLinux_OtherOutput_IsNull(string output) => Assert.Null(HealthScripts.ParseLinux(output));

    [Fact]
    public void ParseWindows_ReadsJson()
    {
        const string json = """
            #< CLIXML
            {"cpu":12.5,"memTotal":16000000,"memFree":4000000,"uptime":7200.5,"disks":[{"m":"C:","s":100,"f":5},{"m":"D:","s":200,"f":150}]}
            """;

        var reading = HealthScripts.ParseWindows(json);

        Assert.NotNull(reading);
        Assert.Equal((12.5, 75.0, 95.0, "C:"), (reading.Cpu, reading.Memory, reading.Disk, reading.DiskMount));
        Assert.Null(reading.Load1);
        Assert.Equal(TimeSpan.FromSeconds(7200.5), reading.Uptime);
    }

    [Fact]
    public void ParseWindows_SingleDiskObject() =>
        Assert.Equal(50, HealthScripts.ParseWindows("""{"cpu":null,"memTotal":1,"memFree":1,"uptime":1,"disks":{"m":"C:","s":10,"f":5}}""")!.Disk);

    [Fact]
    public void WindowsCommand_IsEncodedSoNoShellExpandsIt()
    {
        Assert.StartsWith("powershell -NoProfile -NonInteractive -EncodedCommand ", HealthScripts.Windows, StringComparison.Ordinal);
        Assert.DoesNotContain('$', HealthScripts.Windows);
    }

    [Theory]
    [InlineData(10, 10, 10, HealthStatus.Online, null)]
    [InlineData(85, 10, 10, HealthStatus.Warning, "CPU %85")]
    [InlineData(10, 95, 10, HealthStatus.Warning, "RAM %95")]
    [InlineData(99, 95, 91, HealthStatus.Warning, "Disk / doluluk %91")]
    public void Rules_EvaluateAndDescribe(double cpu, double memory, double disk, HealthStatus status, string? issue)
    {
        var sample = HealthSample.From(Guid.NewGuid(), DateTimeOffset.Now, new HealthReading(cpu, memory, disk, "/", null, TimeSpan.Zero));
        Assert.Equal(status, sample.Status);
        Assert.Equal(issue, HealthRules.Issue(sample));
    }

    [Fact]
    public void Rules_UnreachableIsAnIssue() =>
        Assert.Equal("Erişilemiyor", HealthRules.Issue(HealthSample.Reachability(Guid.NewGuid(), DateTimeOffset.Now, false, "port kapalı")));
}
