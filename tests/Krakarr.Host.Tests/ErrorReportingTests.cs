using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Krakarr.Host.Tests;

public sealed class ErrorReportingTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    [Fact]
    public async Task Problems_carry_a_trace_id_and_no_system_message()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);
        var file = Path.Combine(Directory.CreateTempSubdirectory("krakarr-root").FullName, "file");
        await File.WriteAllTextAsync(file, "x", ct);

        var refused = await client.PostAsJsonAsync("/api/v1/rootfolders", new { path = Path.Combine(file, "movies") }, ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Matches("^[0-9a-f]{32}$", problem.GetProperty("traceId").GetString());
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.StartsWith("Cannot create folder: ", detail);
        Assert.DoesNotContain(file, detail);
    }
}
