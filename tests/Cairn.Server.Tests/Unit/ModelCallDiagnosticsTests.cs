using Cairn.Server.Diagnostics;
using Cairn.Server.Tasks;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Tests.Unit;

public sealed class ModelCallDiagnosticsTests
{
    public static TheoryData<string> RetiredPurposes =>
    [
        "agent" + "_plan",
        "knowledge" + "_rag",
        "support" + "_rag",
        "ci" + "_plan",
        "ci" + "_enhance",
        "voice" + "_asr"
    ];

    [Theory]
    [MemberData(nameof(RetiredPurposes))]
    public async Task ListRejectsRetiredPurposes(string purpose)
    {
        var controller = new AdminModelCallLogsController(null!, new ShanghaiBusinessClock(TimeProvider.System));
        var result = await controller.List(purpose: purpose, ct: TestContext.Current.CancellationToken);
        Assert.IsType<BadRequestResult>(result);
    }
}
