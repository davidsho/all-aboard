using ProjectName.Tests.Integration.Support;

using Reqnroll;

namespace ProjectName.Tests.Integration.Scenarios.Support;

/// <summary>
/// Gives each feature an app of its own, so features can run at the same time. A feature's scenarios share it and run
/// in order.
/// </summary>
[Binding]
public static class Hooks
{
    [BeforeFeature]
    public static void StartTheApp(FeatureContext feature) =>
        feature.FeatureContainer.RegisterInstanceAs(new ProjectNameApp());

    [AfterFeature]
    public static async Task StopTheAppAsync(FeatureContext feature)
    {
        // Nothing to stop if the app never started. Failing here too would hide why.
        if (feature.FeatureContainer.IsRegistered<ProjectNameApp>())
        {
            await feature.FeatureContainer.Resolve<ProjectNameApp>().DisposeAsync();
        }
    }
}
