using AllAboard.Tests.Integration.Scenarios.Drivers;

using Reqnroll;

namespace AllAboard.Tests.Integration.Scenarios.Steps;

[Binding]
public sealed class VersionSteps(VersionDriver version)
{
    [When("I ask AllAboard for its version")]
    public Task WhenIAskForItsVersionAsync() => version.AskAsync();

    [Then("AllAboard answers with version {word}")]
    public void ThenItAnswersWithVersion(string expected) => version.AssertVersion(expected);
}
