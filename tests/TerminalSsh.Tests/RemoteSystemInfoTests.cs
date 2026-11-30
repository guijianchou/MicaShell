using System.Globalization;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class RemoteSystemInfoTests
{
    [Fact]
    public void MetricsUseCpuDeltasAndConvertKilobytesToBytes()
    {
        var parser = new RemoteSystemInfoParser();
        var first = parser.Parse("host=server\nuptime=3600\ncpu=100 0 50 850 0 0 0 0\nmemtotal=1048576\nmemavailable=524288\ndisk=2097152 1048576\n");
        var second = parser.Parse("host=server\nuptime=3605\ncpu=200 0 100 1700 0 0 0 0\nmemtotal=1048576\nmemavailable=524288\ndisk=2097152 1048576\n");
        Assert.True(first.IsSupported);
        Assert.Null(first.CpuPercent);
        Assert.Equal(15, second.CpuPercent!.Value, precision: 6);
        Assert.Equal(1073741824, second.MemoryTotalBytes);
        Assert.Equal(536870912, second.MemoryUsedBytes);
        Assert.Equal(2147483648, second.DiskTotalBytes);
        Assert.Equal(1073741824, second.DiskUsedBytes);
    }

    [Theory]
    [InlineData("unsupported=1")]
    [InlineData("cpu=garbage\nmemtotal=100")]
    [InlineData("cpu=1 2 3\nmemtotal=100")]
    [InlineData("cpu=1 2 3 4\nmemtotal=999999999999999999999999999")]
    public void UnsupportedOrMalformedMetricsAreNotInvented(string output) =>
        Assert.False(new RemoteSystemInfoParser().Parse(output).IsSupported);

    [Fact]
    public void ServerIdentityAndNetworkRatesUseRemoteElapsedTime()
    {
        var parser = new RemoteSystemInfoParser();
        var identity = "\nos=Ubuntu 24.04.3 LTS\nkernel=6.8.0-79-generic\narch=x86_64\ncpumodel=AMD EPYC 7B13\ncores=8\nload=0.10 0.20 0.30";
        var first = parser.Parse(Sample("3600.00", "1000 2000") + identity);
        var second = parser.Parse(Sample("3602.50", "6000 9500", "200 0 100 1700 0 0 0 0") + identity);
        Assert.Null(first.NetworkReceiveBytesPerSecond);
        Assert.Null(first.NetworkSendBytesPerSecond);
        Assert.Equal(2000, second.NetworkReceiveBytesPerSecond);
        Assert.Equal(3000, second.NetworkSendBytesPerSecond);
        Assert.Equal("Ubuntu 24.04.3 LTS", second.OperatingSystem);
        Assert.Equal("6.8.0-79-generic", second.Kernel);
        Assert.Equal("x86_64", second.Architecture);
        Assert.Equal("AMD EPYC 7B13", second.CpuModel);
        Assert.Equal(8, second.CpuCores);
        Assert.Equal("0.10  0.20  0.30", second.LoadAverage);
    }

    [Fact]
    public void OptionalMissingOrMalformedFieldsDoNotInventValuesOrHideBasicMetrics()
    {
        var info = new RemoteSystemInfoParser().Parse(Sample("bad-uptime", "NaN 99") +
            "\ncores=-2\nload=1 nope 3\nmemavailable=99999999\ndisk=10 20");
        Assert.True(info.IsSupported);
        Assert.Equal("—", info.Uptime);
        Assert.Null(info.CpuCores);
        Assert.Equal("", info.LoadAverage);
        Assert.Equal("", info.OperatingSystem);
        Assert.Equal("", info.Kernel);
        Assert.Equal("", info.Architecture);
        Assert.Equal("", info.CpuModel);
        Assert.Null(info.MemoryUsedBytes);
        Assert.Null(info.DiskUsedBytes);
        Assert.Null(info.NetworkReceiveBytesPerSecond);
        Assert.Null(info.NetworkSendBytesPerSecond);
    }

    [Theory]
    [InlineData("2097152", "1572864", 2147483648L, 536870912L)]
    [InlineData("2097152", "2097152", 2147483648L, 0L)]
    [InlineData("2097152", "0", 2147483648L, 2147483648L)]
    [InlineData("0", "0", 0L, 0L)]
    public void SwapCountersReportCapacityAndUsageIncludingNoConfiguredSwap(string total, string free,
        long expectedTotal, long expectedUsed)
    {
        var info = new RemoteSystemInfoParser().Parse(Sample("10", "1000 2000") +
            $"\nswaptotal={total}\nswapfree={free}\n");
        Assert.True(info.IsSupported);
        Assert.Equal(expectedTotal, info.SwapTotalBytes);
        Assert.Equal(expectedUsed, info.SwapUsedBytes);
        Assert.Equal(1073741824, info.MemoryTotalBytes);
        Assert.Equal(536870912, info.MemoryUsedBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("swaptotal=1024")]
    [InlineData("swapfree=512")]
    [InlineData("swaptotal=1024\nswapfree=2048")]
    [InlineData("swaptotal=0\nswapfree=1")]
    [InlineData("swaptotal=-1\nswapfree=0")]
    [InlineData("swaptotal=1024\nswapfree=-1")]
    [InlineData("swaptotal=NaN\nswapfree=0")]
    [InlineData("swaptotal=1024\nswapfree=invalid")]
    [InlineData("swaptotal=9007199254740992\nswapfree=0")]
    [InlineData("swaptotal=1024\nswapfree=9007199254740992")]
    [InlineData("swaptotal=999999999999999999999999999\nswapfree=0")]
    public void MissingOrInvalidSwapIsUnavailableWithoutHidingOtherMetrics(string swap)
    {
        var info = new RemoteSystemInfoParser().Parse(Sample("10", "1000 2000") + "\n" + swap);
        Assert.True(info.IsSupported);
        Assert.Null(info.SwapTotalBytes);
        Assert.Null(info.SwapUsedBytes);
        Assert.Equal(1073741824, info.MemoryTotalBytes);
        Assert.Equal(2147483648, info.DiskTotalBytes);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-1")]
    [InlineData("1e99")]
    [InlineData("")]
    public void MalformedUptimeBreaksRateContinuity(string uptime)
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "100 100"));
        var malformed = parser.Parse(Sample(uptime, "200 200", "200 0 100 1700"));
        var resumed = parser.Parse(Sample("20", "300 300", "300 0 150 2550"));
        Assert.Null(malformed.NetworkReceiveBytesPerSecond);
        Assert.Null(resumed.NetworkReceiveBytesPerSecond);
        Assert.Null(resumed.CpuPercent);
    }

    [Fact]
    public void RebootResetsBothBaselinesEvenWhenCountersHappenToBeLarger()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("1000", "100 200"));
        var reboot = parser.Parse(Sample("2", "10000 20000", "200 0 100 1700 0 0 0 0"));
        Assert.Null(reboot.CpuPercent);
        Assert.Null(reboot.NetworkReceiveBytesPerSecond);
        var next = parser.Parse(Sample("4", "12000 24000", "300 0 150 2550 0 0 0 0"));
        Assert.Equal(15, next.CpuPercent!.Value, 6);
        Assert.Equal(1000, next.NetworkReceiveBytesPerSecond);
        Assert.Equal(2000, next.NetworkSendBytesPerSecond);
    }

    [Fact]
    public void NetworkCounterRollbackResetsBothDirectionsWithoutLosingCpu()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "1000 2000"));
        var reset = parser.Parse(Sample("12", "10 4000", "200 0 100 1700 0 0 0 0"));
        Assert.Equal(15, reset.CpuPercent!.Value, 6);
        Assert.Null(reset.NetworkReceiveBytesPerSecond);
        Assert.Null(reset.NetworkSendBytesPerSecond);
        var next = parser.Parse(Sample("14", "2010 8000", "300 0 150 2550 0 0 0 0"));
        Assert.Equal(1000, next.NetworkReceiveBytesPerSecond);
        Assert.Equal(2000, next.NetworkSendBytesPerSecond);
    }

    [Fact]
    public void CpuCounterRollbackResetsTheSampleInsteadOfShowingClampedPercentage()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "1000 2000"));
        var reset = parser.Parse(Sample("12", "3000 4000", "90 0 1000 10000 0 0 0 0"));
        Assert.Null(reset.CpuPercent);
        Assert.Null(reset.NetworkReceiveBytesPerSecond);
    }

    [Fact]
    public void DuplicateTimeCannotGenerateRatesAndExplicitResetStartsANewConnection()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "1000 2000"));
        var duplicate = parser.Parse(Sample("10", "3000 4000", "200 0 100 1700 0 0 0 0"));
        Assert.Null(duplicate.CpuPercent);
        Assert.Null(duplicate.NetworkReceiveBytesPerSecond);
        parser.Reset();
        var reconnected = parser.Parse(Sample("12", "5000 6000", "300 0 150 2550 0 0 0 0"));
        Assert.Null(reconnected.CpuPercent);
        Assert.Null(reconnected.NetworkReceiveBytesPerSecond);
    }

    [Fact]
    public void LargeUnsignedNetworkCountersKeepSmallDeltasAccurate()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "18446744073709550000 18446744073709550000"));
        var info = parser.Parse(Sample("12", "18446744073709551000 18446744073709551600", "200 0 100 1700 0 0 0 0"));
        Assert.Equal(500, info.NetworkReceiveBytesPerSecond);
        Assert.Equal(800, info.NetworkSendBytesPerSecond);
    }

    [Fact]
    public void UnsupportedSnapshotResetsPreviousMetrics()
    {
        var parser = new RemoteSystemInfoParser();
        parser.Parse(Sample("10", "1000 2000"));
        Assert.False(parser.Parse("unsupported=1").IsSupported);
        var resumed = parser.Parse(Sample("12", "3000 4000", "200 0 100 1700 0 0 0 0"));
        Assert.Null(resumed.CpuPercent);
        Assert.Null(resumed.NetworkReceiveBytesPerSecond);
    }

    [Fact]
    public async Task IndependentMonitorValidatesItsProfileBeforeAnyNetworkAccess()
    {
        var invalid = new ConnectionProfile { Name = "invalid", Host = "", Username = "user" };
        await using var monitor = new RemoteWorkspaceService(invalid, new("", ""),
            new KnownHostsStore(Path.GetTempPath()), _ => throw new InvalidOperationException("No network access expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => monitor.GetSystemInfoAsync());
    }

    private static string Sample(string uptime, string network, string cpu = "100 0 50 850 0 0 0 0") =>
        $"host=server\nuptime={uptime}\ncpu={cpu}\nmemtotal=1048576\nmemavailable=524288\ndisk=2097152 1048576\nnetwork={network}\n";

    [Theory]
    [InlineData("en-US", "Enter a connection name.")]
    [InlineData("zh-CN", "请填写连接名称。")]
    [InlineData("de-DE", "Enter a connection name.")]
    public void CoreDefaultsToEnglishAndSupportsChineseOnly(string culture, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, new ConnectionProfile().Validate());
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
