using Krakarr.Plugins;

namespace Krakarr.Host.Endpoints;

/// <param name="Kind">What the plugins are for, e.g. "subtitles".</param>
/// <param name="Directory">The folder on the server plugins of this kind are put in.</param>
public sealed record PluginListDto(string Kind, string Directory, IReadOnlyList<PluginInfo> Plugins);

/// <summary>Plugins of every kind. They are only ever added by hand, as files on the server: there is no upload.</summary>
public static class PluginEndpoints
{
    public static IEndpointRouteBuilder MapPluginEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/plugins").WithTags("Plugins");
        group.MapGet("/", (IEnumerable<IPluginHost> hosts) => hosts.Select(List));
        group.MapGet("/{kind}", (string kind, IEnumerable<IPluginHost> hosts) => Find(hosts, kind) is { } host ? Results.Ok(List(host)) : Results.NotFound());
        group.MapPost("/{kind}/scan", ScanAsync);
        group.MapPost("/{kind}/{id}/load", LoadAsync);
        group.MapPost("/{kind}/{id}/unload", UnloadAsync);
        return app;
    }

    private static async Task<IResult> ScanAsync(string kind, IEnumerable<IPluginHost> hosts, CancellationToken ct)
    {
        if (Find(hosts, kind) is not { } host) return Results.NotFound();
        await host.ScanAsync(ct);
        return Results.Ok(List(host));
    }

    private static async Task<IResult> LoadAsync(string kind, string id, IEnumerable<IPluginHost> hosts, CancellationToken ct) =>
        Find(hosts, kind) is { } host && await host.LoadAsync(id, ct) ? Results.Ok(List(host)) : Results.NotFound();

    private static async Task<IResult> UnloadAsync(string kind, string id, IEnumerable<IPluginHost> hosts, CancellationToken ct) =>
        Find(hosts, kind) is { } host && await host.UnloadAsync(id, ct) ? Results.Ok(List(host)) : Results.NotFound();

    private static IPluginHost? Find(IEnumerable<IPluginHost> hosts, string kind) =>
        hosts.FirstOrDefault(h => string.Equals(h.Kind, kind, StringComparison.OrdinalIgnoreCase));

    private static PluginListDto List(IPluginHost host) => new(host.Kind, host.PluginsDirectory, host.List());
}
