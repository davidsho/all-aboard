using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Mvc.Testing;

namespace ProjectName.Tests.Integration.Support;

/// <summary>The real app, as Program.cs builds it.</summary>
public sealed class ProjectNameApp : WebApplicationFactory<Program>
{
    public async Task<string> ReadVersionAsync()
    {
        using var client = CreateClient();
        var answer = await client.GetFromJsonAsync<ReportedVersion>("/api/version", JsonSerializerOptions.Web);
        return answer?.Version ?? throw new InvalidOperationException("The app returned no version.");
    }

    private sealed record ReportedVersion(string? Version);
}
