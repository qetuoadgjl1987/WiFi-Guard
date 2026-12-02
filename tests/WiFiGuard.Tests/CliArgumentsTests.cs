using System.Text.Json;
using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public class CliArgumentsTests
{
    [Theory]
    [InlineData("watch", "--adapter", "bad")]
    [InlineData("watch", "--adapter")]
    [InlineData("watch")]
    [InlineData("watch", "--config", "test.json", "--auto-recover", "--recover-once")]
    [InlineData("watch", "--config", "test.json", "--auto-recover", "--samples", "1")]
    [InlineData("watch", "--config", "test.json", "--samples", "0")]
    [InlineData("watch", "--config", "test.json", "--unknown")]
    [InlineData("adapters", "--auto-recover")]
    [InlineData("adapters", "--json", "--json")]
    public void R18_InvalidArgumentsRejectedBeforeAnyHostAction(params string[] args)=>Assert.Throws<ArgumentException>(()=>CliArguments.Parse(args));
    [Fact] public void DefaultModeAndConfigRoundTripRemainObserve()
    {
        var args=CliArguments.Parse(["watch","--adapter",Guid.NewGuid().ToString()]);
        Assert.False(args.AutoRecover); Assert.False(args.RecoverOnce);
        var options=HealthPolicyTests.Options;
        var json=JsonSerializer.Serialize(options,GuardOptions.Json);
        var parsed=GuardOptions.Parse(json);
        Assert.Equal(options.Identity,parsed.Identity); Assert.Equal("Observe",parsed.Mode);
        Assert.DoesNotContain("\"identity\"",json);
    }
    [Fact] public void R17_SingleUseHandoffCannotImplicitlyEnableAuto()
    {
        var args=CliArguments.Parse(["watch","--config","test.json","--recover-once"]);
        var elevated=args.ElevatedArguments(false,"C:\\配置 空格\\test.json").ToArray();
        Assert.Contains("--recover-once",elevated); Assert.DoesNotContain("--auto-recover",elevated);
    }
}
