using Microsoft.Extensions.Configuration;
using nb;
using nb.Transcript;

namespace nb.Tests;

// A reply cut off at the output cap. The cap was a fixed 10,000 tokens, and a thinking
// model asked for a whole program spent all of it thinking: the reply came back with no
// text and finish reason length, nb ended the run "ok" with nothing said, and an answer
// sheet beside it read the silence as a pause and answered "go ahead" until its turns ran
// out. A cut-off reply now ends the run as max_output, and a provider entry sets its cap.
public class MaxOutputTests
{
    private static IConfiguration Config(string? mockCap = null, string? bigCap = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Mock",
            ["Harness"] = "nb",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:MaxOutputTokens"] = mockCap,
            ["ChatProviders:1:Name"] = "big",
            ["ChatProviders:1:Provider"] = "Mock",
            ["ChatProviders:1:MaxOutputTokens"] = bigCap,
        }).Build();

    private const string Sheet = """
        ## go-ahead
        That sounds right. Go ahead.
        """;

    [Fact]
    public async Task CutOffReply_EndsTheRunAsMaxOutput_AndKeepsItsText()
    {
        var r = await Nb.Program().Run("MOCK:length=def main():").RunAsync(Config(), NbFacadeTests.Options());

        Assert.Equal(ExitReasons.MaxOutput, r.ExitReason);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("def main():", r.Answer);
    }

    [Fact]
    public async Task CutOffReply_WithNoText_IsStillMaxOutput()
    {
        var r = await Nb.Program().Run("MOCK:length=").RunAsync(Config(), NbFacadeTests.Options());

        Assert.Equal(ExitReasons.MaxOutput, r.ExitReason);
    }

    [Fact]
    public async Task CutOffReply_IsNotAnsweredByTheOracle()
    {
        var r = await Nb.Program().Oracle(Sheet).Run("MOCK:length=Here is the script MOCK:oracle=go-ahead")
            .RunAsync(Config(), NbFacadeTests.Options());

        Assert.Equal(ExitReasons.MaxOutput, r.ExitReason);
        Assert.Equal(0, r.OracleTurns);
    }

    [Fact]
    public async Task Cap_DefaultsToTenThousand()
    {
        var r = await Nb.Program().Run("MOCK:maxout").RunAsync(Config(), NbFacadeTests.Options());
        Assert.Equal("10000", r.Answer);
    }

    [Fact]
    public async Task Cap_IsTheActiveEntrys()
    {
        var r = await Nb.Program().Run("MOCK:maxout").RunAsync(Config(mockCap: "32000"), NbFacadeTests.Options());
        Assert.Equal("32000", r.Answer);
    }

    // The exams run this way: the config's active entry is Mock and the program names the
    // provider, so the cap has to follow the switch, not the entry nb started on.
    [Fact]
    public async Task Cap_FollowsAProviderSwitch()
    {
        var r = await Nb.Program().Provider("big").Run("MOCK:maxout")
            .RunAsync(Config(bigCap: "64000"), NbFacadeTests.Options());
        Assert.Equal("64000", r.Answer);
    }

    [Fact]
    public void MaxOutput_IsALimit()
        => Assert.Equal(3, ExitReasons.ToExitCode(ExitReasons.MaxOutput));
}
