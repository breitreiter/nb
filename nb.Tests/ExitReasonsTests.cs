using nb.Transcript;

namespace nb.Tests;

public class ExitReasonsTests
{
    [Theory]
    [InlineData(ExitReasons.Ok, 0)]
    [InlineData(ExitReasons.ProviderError, 2)]
    [InlineData(ExitReasons.RateLimited, 3)]
    [InlineData(ExitReasons.MaxToolCalls, 3)]
    [InlineData(ExitReasons.ToolErrorLimit, 3)]
    [InlineData(ExitReasons.TokenBudget, 3)]
    [InlineData(ExitReasons.TimeBudget, 3)]
    [InlineData(ExitReasons.ApprovalDenied, 4)]
    public void KnownReasons_MapToTheirDocumentedCode(string reason, int code)
        => Assert.Equal(code, ExitReasons.ToExitCode(reason));
}
