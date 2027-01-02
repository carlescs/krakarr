using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Notifications;

/// <summary>An agent as the settings page reads and writes it; its secrets are masked (<see cref="PluginFields.Hide"/>).</summary>
/// <param name="Type">Name of the service. When it isn't one of those listed, its plugin isn't loaded: all its settings are masked and can't be changed.</param>
public sealed record NotificationAgentDto(int Id, string Name, string Type, bool Enabled, IReadOnlyList<NotificationEvents>? Events, PluginValues? Settings);

/// <summary>A kind of service an agent can use.</summary>
public sealed record NotificationServiceDto(string Name, string DisplayName, string? Hint, IReadOnlyList<PluginField> Fields);

public sealed record NotificationTestResult(bool Success, string Message);

/// <summary>Admins' agents (Discord, Telegram, webhooks…). The bell's notifications live under <c>/api/v1/notifications</c>.</summary>
public static class NotificationAgentEndpoints
{
    /// <summary>Every event is sent to each of them, so their number is bounded.</summary>
    public const int MaxAgents = 50;

    public static IEndpointRouteBuilder MapNotificationAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notification-agents").WithTags("Notification agents");
        group.MapGet("/", ListAsync);
        group.MapPost("/", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);

        group.MapGet("/services", (NotificationSender sender) => sender.Services.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(s => new NotificationServiceDto(s.Name, s.DisplayName, s.Descriptor.Hint, s.Descriptor.Fields)));

        // Sends a test message with the values in the form, saved or not.
        group.MapPost("/test", TestAsync);
        return app;
    }

    private static async Task<IReadOnlyList<NotificationAgentDto>> ListAsync(KrakarrDbContext db, NotificationSender sender, CancellationToken ct) =>
        (await db.NotificationAgents.AsNoTracking().OrderBy(a => a.Name).ThenBy(a => a.Id).ToListAsync(ct)).ConvertAll(a => Dto(a, sender));

    private static async Task<IResult> CreateAsync(NotificationAgentDto input, KrakarrDbContext db, NotificationSender sender, CancellationToken ct)
    {
        var (service, settings) = Resolve(input, null, sender);
        if ((NameProblem(input) ?? SettingsProblem(service, settings)) is { } problem) return BadRequest(problem);
        if (await db.NotificationAgents.CountAsync(ct) >= MaxAgents) return BadRequest($"There can be at most {MaxAgents} notification agents");
        var agent = new NotificationAgent { Name = input.Name.Trim(), Type = service!.Name };
        Apply(agent, input, settings);
        db.NotificationAgents.Add(agent);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/notification-agents/{agent.Id}", Dto(agent, sender));
    }

    private static async Task<IResult> UpdateAsync(int id, NotificationAgentDto input, KrakarrDbContext db, NotificationSender sender, CancellationToken ct)
    {
        var agent = await db.NotificationAgents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return Results.NotFound();
        var (service, settings) = Resolve(input, agent, sender);
        // While its plugin isn't loaded, an agent can still be renamed, turned off or told about other events.
        var unavailable = service is null && SameService(input.Type, agent.Type);
        if ((NameProblem(input) ?? (unavailable ? null : SettingsProblem(service, settings))) is { } problem) return BadRequest(problem);
        agent.Type = service?.Name ?? agent.Type;
        Apply(agent, input, settings);
        await db.SaveChangesAsync(ct);
        return Results.Ok(Dto(agent, sender));
    }

    private static async Task<IResult> DeleteAsync(int id, KrakarrDbContext db, CancellationToken ct) =>
        await db.NotificationAgents.Where(a => a.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> TestAsync(NotificationAgentDto input, KrakarrDbContext db, NotificationSender sender, CancellationToken ct)
    {
        var stored = input.Id > 0 ? await db.NotificationAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == input.Id, ct) : null;
        var (service, settings) = Resolve(input, stored, sender);
        if (SettingsProblem(service, settings) is { } problem) return BadRequest(problem);
        var result = await sender.SendAsync(service!, settings, NotificationMessage.Sample(), ct);
        return Results.Ok(result.Delivered
            ? new NotificationTestResult(true, "Test notification sent")
            : new NotificationTestResult(false, $"The test failed: {result.Problem}"));
    }

    private static IResult BadRequest(string problem) => Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// The service, null while its plugin isn't loaded, and the settings to use: masked secrets are filled in from
    /// <paramref name="stored"/> when they would go to the same place.
    /// </summary>
    private static (INotificationService? Service, PluginValues Settings) Resolve(NotificationAgentDto input, NotificationAgent? stored, NotificationSender sender)
    {
        var service = sender.Find(input.Type);
        var known = SameService(input.Type, stored?.Type) ? stored?.Settings : null;
        return (service, PluginFields.Restore(service?.Descriptor.Fields, Trimmed(input.Settings), known) ?? []);
    }

    /// <summary>Tokens are pasted, often with a space or line break around them.</summary>
    private static PluginValues? Trimmed(PluginValues? values) => values is null ? null : new(values.Select(v =>
        v.Value.ValueKind == JsonValueKind.String ? KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value.GetString()!.Trim())) : v));

    private static bool SameService(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? NameProblem(NotificationAgentDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) return "Enter a name";
        return input.Name.Trim().Length > NotificationAgent.MaxNameLength ? $"The name can have at most {NotificationAgent.MaxNameLength} characters" : null;
    }

    private static string? SettingsProblem(INotificationService? service, PluginValues settings) =>
        service is null ? "The plugin of this service isn't loaded" : NotificationSender.Problem(service, settings);

    private static void Apply(NotificationAgent agent, NotificationAgentDto input, PluginValues settings)
    {
        agent.Name = input.Name.Trim();
        agent.Enabled = input.Enabled;
        agent.Events = (input.Events ?? []).Aggregate(NotificationEvents.None, (all, e) => all | e) & NotificationEvents.All;
        agent.Settings = settings;
    }

    private static NotificationAgentDto Dto(NotificationAgent a, NotificationSender sender) => new(a.Id, a.Name, a.Type, a.Enabled,
        Enum.GetValues<NotificationEvents>().Where(e => e is not NotificationEvents.None and not NotificationEvents.All && a.Events.HasFlag(e)).ToList(),
        PluginFields.Hide(sender.Find(a.Type)?.Descriptor.Fields, a.Settings));
}
