using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Krakarr.MediaServers;

/// <param name="Available">False while its plugin isn't loaded: then only its name is known.</param>
/// <param name="PlayStatus">It can report what was watched.</param>
/// <param name="Accounts">Play status is per account, so users can be linked to them.</param>
/// <param name="Links">Titles can be opened in it.</param>
/// <param name="Connection">How it is set up; null while it isn't in use.</param>
public sealed record MediaServerDto(string Name, string DisplayName, string? Hint, bool Available, IReadOnlyList<PluginField> Fields,
    bool PlayStatus, bool Accounts, bool Links, MediaServerConnection? Connection);

/// <summary>Setting up media servers. Everything is under <c>/api/v1/settings</c>, so for admins only (RoleAccess).</summary>
public static class MediaServerSettingsEndpoints
{
    /// <summary>The servers share a settings row, so they are saved one at a time.</summary>
    private static readonly SemaphoreSlim Saving = new(1, 1);

    public static IEndpointRouteBuilder MapMediaServerSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/settings/media-servers").WithTags("Settings");
        group.MapGet("/", ListAsync);
        group.MapPut("/{name}", SaveAsync);
        group.MapDelete("/{name}", DeleteAsync);
        group.MapPost("/{name}/test", TestAsync);
        group.MapPost("/{name}/accounts", AccountsAsync);
        return app;
    }

    private static async Task<IReadOnlyList<MediaServerDto>> ListAsync(MediaServerDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        var connections = (await settings.GetAsync<MediaServersSettings>(ct)).Servers;
        return directory.Servers.Select(s => s.Name).Union(connections.Keys)
            .Select(name => ToDto(name, directory.Find(name), connections.GetValueOrDefault(name)))
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static MediaServerDto ToDto(string name, IMediaServer? server, MediaServerConnection? connection)
    {
        var shown = connection is null ? null : connection with { Settings = PluginFields.Hide(server?.Descriptor.Fields, connection.Settings) ?? [] };
        if (server is null) return new(name, name, null, false, [], false, false, false, shown);
        var (fields, features, hint) = server.Descriptor;
        return new(server.Name, server.DisplayName, hint, true, fields, features.HasFlag(MediaServerFeatures.PlayStatus),
            features.HasFlag(MediaServerFeatures.Accounts), features.HasFlag(MediaServerFeatures.Links), shown);
    }

    private static async Task<IResult> SaveAsync(string name, MediaServerConnection input, MediaServerDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        await Saving.WaitAsync(ct);
        try
        {
            var servers = (await settings.GetAsync<MediaServersSettings>(ct)).Servers;
            var server = directory.Find(name);
            var key = server?.Name ?? name;
            var stored = servers.GetValueOrDefault(key);
            if (server is null && stored is null) return Results.NotFound();

            var connection = input with
            {
                Settings = Restore(server, input, stored),
                PathMappings = input.PathMappings ?? [],
                DefaultAccount = string.IsNullOrWhiteSpace(input.DefaultAccount) ? null : input.DefaultAccount.Trim(),
            };
            var problem = server is null ? null : MediaServerDirectory.Problem(server, connection.Settings);
            if ((problem ?? MappingsProblem(connection.PathMappings)) is { } message) return BadRequest(message);

            await settings.SaveAsync(new MediaServersSettings { Servers = new(servers) { [key] = connection } }, ct);
            return Results.Ok(ToDto(key, server, connection));
        }
        finally
        {
            Saving.Release();
        }
    }

    private static async Task<IResult> DeleteAsync(string name, ISettingsService settings, CancellationToken ct)
    {
        await Saving.WaitAsync(ct);
        try
        {
            var servers = new Dictionary<string, MediaServerConnection>((await settings.GetAsync<MediaServersSettings>(ct)).Servers);
            if (!servers.Remove(name)) return Results.NotFound();
            await settings.SaveAsync(new MediaServersSettings { Servers = servers }, ct);
            return Results.NoContent();
        }
        finally
        {
            Saving.Release();
        }
    }

    private static async Task<IResult> TestAsync(string name, MediaServerConnection input, MediaServerDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        if (directory.Find(name) is not { } server) return Results.NotFound();
        var values = Restore(server, input, (await settings.GetAsync<MediaServersSettings>(ct)).Servers.GetValueOrDefault(server.Name));
        if (MediaServerDirectory.Problem(server, values) is { } problem) return Results.Ok(new MediaServerTestResult(false, Message: problem));
        try
        {
            return Results.Ok(await server.TestAsync(values, ct));
        }
        catch (MediaServerException ex)
        {
            return Results.Ok(new MediaServerTestResult(false, Message: ex.Message));
        }
    }

    /// <summary>The accounts of a server that may not be saved yet, to pick the default one.</summary>
    private static async Task<IResult> AccountsAsync(string name, MediaServerConnection input, MediaServerDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        if (directory.Find(name) is not { } server) return Results.NotFound();
        var values = Restore(server, input, (await settings.GetAsync<MediaServersSettings>(ct)).Servers.GetValueOrDefault(server.Name));
        if (MediaServerDirectory.Problem(server, values) is { } problem) return BadRequest(problem);
        try
        {
            return Results.Ok(await server.AccountsAsync(values, ct));
        }
        catch (MediaServerException ex)
        {
            return Results.Problem($"Cannot list the {server.DisplayName} accounts: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static PluginValues Restore(IMediaServer? server, MediaServerConnection input, MediaServerConnection? stored) =>
        PluginFields.Restore(server?.Descriptor.Fields, input.Settings, stored?.Settings) ?? [];

    private static string? MappingsProblem(List<PathMapping> mappings)
    {
        if (mappings.Count > PluginFields.MaxPathMappings) return $"Add at most {PluginFields.MaxPathMappings} path mappings";
        return mappings.Any(m => string.IsNullOrWhiteSpace(m?.From) || string.IsNullOrWhiteSpace(m.To)) ? "Each path mapping needs both paths" : null;
    }

    private static IResult BadRequest(string message) => Results.Problem(message, statusCode: StatusCodes.Status400BadRequest);
}
