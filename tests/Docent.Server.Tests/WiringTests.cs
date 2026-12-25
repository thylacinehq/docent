using Docent.Core;
using Docent.Gate;
using Docent.Server;

namespace Docent.Server.Tests;

/// <summary>The report's self-test against the real masker.</summary>
public class WiringTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Self_test_passes_on_the_real_masker(bool groupByMasked)
    {
        var policy = new Policy { PiiPacks = [.. ResultMasker.DefaultPacks.Keys], AllowGroupByMasked = groupByMasked };
        var failed = ProofReport.SelfTest(new ResultMasker(), policy).Where(r => !r.Passed).Select(r => r.Check);
        Assert.Empty(failed);
    }
}
