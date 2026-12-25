using ProjectName.Tests.Integration.Scenarios.Drivers;

using Reqnroll;

namespace ProjectName.Tests.Integration.Scenarios.Steps;

[Binding]
public sealed class VersionSteps(VersionDriver version)
{
    [When("I ask ProjectName for its version")]
    public Task WhenIAskForItsVersionAsync() => version.AskAsync();

    [Then("ProjectName answers with version {word}")]
    public void ThenItAnswersWithVersion(string expected) => version.AssertVersion(expected);
}
