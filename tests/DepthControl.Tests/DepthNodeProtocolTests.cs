using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class DepthNodeProtocolTests
{
    [Fact]
    public void GoldenFramesDecodeTerminalVoltageAndSignedTemperature()
    {
        var status = DepthNodeProtocol.ParseStatus([0xA0, 0x5B, 0xCC, 0x5B, 6, 0x6C, 0, 42]);
        Assert.Equal(2345.6, status.LatestMv);
        Assert.Equal(2350, status.MeanMv);
        Assert.Equal(12, status.SpanMv);
        Assert.Equal(42, status.Sequence);
        var info = DepthNodeProtocol.ParseInfo([0x10, 1, 0x10, 0x0E, 0xE5, 0x0C, 0xFE, 0]);
        Assert.Equal(3600, info.UptimeSeconds);
        Assert.Equal(3301, info.VddaMv);
        Assert.Equal(-2, info.TemperatureC);
    }

    [Fact]
    public void InvalidIsReservedAndZeroVoltageRemainsValid()
    {
        var status = DepthNodeProtocol.ParseStatus([0xFF, 0xFF, 0, 0, 0, 0, 0, 0]);
        Assert.Null(status.LatestMv);
        Assert.Equal(0, status.MeanMv);
        Assert.Throws<ArgumentException>(() => DepthNodeProtocol.ParseStatus(new byte[7]));
    }

    [Fact]
    public void ConfigurationBuildersFollowDingoMagicAndEndianContract()
    {
        var write = DepthNodeProtocol.Write(0x680, 0x2300, 9, 20);
        Assert.Equal(0x681u, write.Id);
        Assert.Equal(new byte[] { 2, 0, 0x23, 9, 20, 0, 0, 0 }, write.Data);
        Assert.Equal(new byte[] { 30, 1, 3, 8, 0, 0, 0, 0 }, DepthNodeProtocol.Burn(0x680).Data);
        Assert.Null(DepthNodeProtocol.ParseReply([0x46, 1, 0, 0, 0, 0, 0, 0]));
        Assert.Equal("0.5.258", DepthNodeProtocol.ParseVersion(0x02010500));
        Assert.Throws<ArgumentOutOfRangeException>(() => DepthNodeProtocol.AssignedBase(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => DepthNodeProtocol.Read(0x681, 0, 0));
    }

    [Fact]
    public void CrcUsesAllNineRawWordsAndReportPeriodRoundsAsFirmware()
    {
        uint[] words = [9, 50, 2, 10, DepthNodeProtocol.FloatWord(.15f), DepthNodeProtocol.FloatWord(2),
            DepthNodeProtocol.FloatWord(100), DepthNodeProtocol.FloatWord(4), DepthNodeProtocol.FloatWord(3)];
        Assert.Equal(0x6C, DepthNodeProtocol.FilterCrc(words));
        words[0] = 1; words[2] = 0;
        Assert.Equal(0xD1, DepthNodeProtocol.FilterCrc(words));
        Assert.Equal(20, DepthNodeProtocol.ActualReportPeriod(15));
        Assert.Equal(10, DepthNodeProtocol.ActualReportPeriod(14));
    }
}
