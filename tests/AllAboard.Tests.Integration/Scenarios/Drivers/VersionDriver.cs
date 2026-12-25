using AllAboard.Tests.Integration.Support;

using Shouldly;

namespace AllAboard.Tests.Integration.Scenarios.Drivers;

/// <summary>Asks the app for its version.</summary>
public sealed class VersionDriver(AllAboardApp app)
{
    private string? _answer;

    public async Task AskAsync() => _answer = await app.ReadVersionAsync();

    public void AssertVersion(string expected) => _answer.ShouldBe(expected);
}
