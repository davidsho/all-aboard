using System.Net;

using ProjectName.Tests.Integration.Support;

using Shouldly;

using Xunit;

namespace ProjectName.Tests.Integration;

public sealed class OneOriginTests
{
    [Fact]
    public async Task The_app_serves_the_UI_and_the_API_from_one_address()
    {
        await using var app = new ProjectNameApp();
        using var client = app.CreateClient();

        using var page = await client.GetAsync("/", TestContext.Current.CancellationToken);
        using var api = await client.GetAsync("/api/version", TestContext.Current.CancellationToken);

        page.StatusCode.ShouldBe(HttpStatusCode.OK, "build the UI first, with ./verify.sh or 'npm run build' in ui/");
        (await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("<app-root");
        api.StatusCode.ShouldBe(HttpStatusCode.OK);
        api.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe("application/json");
    }
}
