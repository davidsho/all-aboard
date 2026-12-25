using ProjectName.Tests.Integration.Support;

using Shouldly;

namespace ProjectName.Tests.Integration.Scenarios.Drivers;

/// <summary>Asks the app for its version.</summary>
public sealed class VersionDriver(ProjectNameApp app)
{
    private string? _answer;

    public async Task AskAsync() => _answer = await app.ReadVersionAsync();

    public void AssertVersion(string expected) => _answer.ShouldBe(expected);
}
