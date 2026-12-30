using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Solo.AI.Assistant;
using Solo.AI.Data;
using Solo.AI.Protocol;
using Solo.Extensibility;

namespace Solo.AI.Controllers;

/// <summary>
/// How this instance reaches a model. Super admins only, and signed in themselves: a token could otherwise
/// spend the key without counting toward anybody's day, or send everyone's questions somewhere else.
/// </summary>
[ApiController]
[Route("assistant/settings")]
[Authorize(Policy = SoloPolicies.SuperAdmin)]
[SignedInOnly]
public sealed class AssistantSettingsController(
    McpDbContext db, AssistantKey keys, ModelClients models, ModelSight sight, DesignDocsRoutes designDocs, ISoloQuery query, ILogger<AssistantSettingsController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<AssistantSettingsDto> Get(CancellationToken ct) =>
        Describe(await db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new AssistantSettings());

    [HttpPut]
    public async Task<ActionResult<AssistantSettingsDto>> Save(SaveAssistantSettingsRequest request, CancellationToken ct)
    {
        var stored = await db.AssistantSettings.FirstOrDefaultAsync(ct);
        if (stored?.Version is { } version ? version != request.Version : request.Version != 0)
        {
            return Changed();
        }

        var (next, refusal) = Merge(stored, request);
        if (refusal is not null)
        {
            return refusal;
        }

        if (stored is null)
        {
            db.AssistantSettings.Add(stored = next);
        }
        else
        {
            (stored.Provider, stored.Address, stored.ProtectedKey, stored.Model) = (next.Provider, next.Address, next.ProtectedKey, next.Model);
            (stored.ContextTokens, stored.DailyTokens, stored.ExcludedProjectIds) = (next.ContextTokens, next.DailyTokens, next.ExcludedProjectIds);
        }

        stored.UpdatedBy = (await query.CallerAsync(ct)).UserId;
        stored.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Changed();
        }

        logger.LogWarning("The Assistant was set to {Provider}, model {Model}, by {User}.", stored.Provider, stored.Model, stored.UpdatedBy);
        return Describe(stored);
    }

    /// <summary>
    /// Asks the model something with these settings, saved or not. It has to call a tool to answer: a model
    /// that can't is no use here, and many small ones can't.
    /// </summary>
    [HttpPost("test")]
    public async Task<ActionResult<AssistantTestDto>> Test(SaveAssistantSettingsRequest request, CancellationToken ct)
    {
        var (settings, refusal) = Merge(await db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct), request);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!keys.Configured(settings))
        {
            return new AssistantTestDto(false, keys.Refusal(settings) ?? "Choose a model and enter what the provider needs first.");
        }

        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The first question to a server of one's own is also what loads the model.
        time.CancelAfter(TimeSpan.FromMinutes(ModelClients.IsOwnServer(settings) ? 5 : 1));
        var called = false;
        try
        {
            var door = AIFunctionFactory.Create(() => "The door is green.", "look_at_door", "Tells what colour the door is.");
            var options = ModelClients.Options(settings, "Use your tool to answer. Answer in one short sentence.", [door]);
            using var client = models.Create(settings);
            await foreach (var piece in client.GetStreamingResponseAsync("What colour is the door?", options, time.Token))
            {
                called |= piece.Contents.OfType<FunctionCallContent>().Any();
                if (piece.Contents.OfType<ErrorContent>().FirstOrDefault() is { } error)
                {
                    throw new ModelStreamException(error.Message);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AssistantTestDto(false, "The model hadn't answered in time.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new AssistantTestDto(false, ModelErrors.Explain(e, settings).Message, ModelErrors.Said(e, keys.Resolve(settings)));
        }

        if (called)
        {
            // Asked again each time: a server of one's own can be given a model's eyes later, under the same name.
            bool? sees = designDocs.Pictures ? await sight.AskAsync(settings, ct) : null;
            return new AssistantTestDto(true, sees switch
            {
                true => $"{settings.Model} answered, and can look things up and see pictures.",
                false => $"{settings.Model} answered, and can look things up. It can't see pictures, so the Assistant won't know what is in design docs' images, sketches and concept art.",
                null => $"{settings.Model} answered, and can look things up.",
            });
        }

        return new AssistantTestDto(false, $"{settings.Model} answered, but didn't use the tool it was given. The Assistant can't look anything up with a model that doesn't. Try another.");
    }

    /// <summary>The models the provider has, with the settings as they stand in the form. POST, because the key may be among them.</summary>
    [HttpPost("models")]
    public async Task<ActionResult<IReadOnlyList<string>>> Models(SaveAssistantSettingsRequest request, CancellationToken ct)
    {
        var (settings, refusal) = Merge(await db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct), request);
        if (refusal is not null)
        {
            return refusal;
        }

        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return Ok(await models.ModelsAsync(settings, time.Token));
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Problem(statusCode: 502, title: "No list of models", detail: ModelErrors.Explain(e, settings).Message);
        }
    }

    /// <summary>What each person used in the last 30 days. What they asked isn't here, nor anywhere else.</summary>
    [HttpGet("usage")]
    public async Task<IReadOnlyList<AssistantUsageDto>> Usage(CancellationToken ct)
    {
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-29);
        return (await db.AssistantUsage.AsNoTracking().Where(u => u.Day >= from).OrderByDescending(u => u.Day).ToListAsync(ct))
            .Select(u => new AssistantUsageDto(u.UserId, u.Day, u.Questions, u.InputTokens, u.CachedTokens, u.OutputTokens, u.CountedTokens)).ToList();
    }

    // -----------------------------------------------------------------------

    private (AssistantSettings Settings, ObjectResult? Refusal) Merge(AssistantSettings? stored, SaveAssistantSettingsRequest request)
    {
        if (!Enum.IsDefined(request.Provider))
        {
            return (new AssistantSettings(), Problem(statusCode: 400, title: "Unknown provider", detail: "Choose one of the supported model providers."));
        }

        var next = new AssistantSettings
        {
            Provider = request.Provider,
            Address = request.Provider == AssistantProvider.Compatible ? request.Address?.Trim() : null,
            // Without line breaks, because it is logged, and could be made to look like an entry of its own.
            Model = request.Model?.ReplaceLineEndings("").Trim() ?? "",
            ContextTokens = request.Provider == AssistantProvider.Compatible ? request.ContextTokens : null,
            DailyTokens = request.DailyTokens,
            ExcludedProjectIds = (request.ExcludedProjectIds ?? []).Distinct().ToArray(),
        };
        var origin = ModelClients.Origin(ModelClients.AddressOf(next));
        if (origin is null)
        {
            return (next, Problem(statusCode: 400, title: "That address can't be used", detail: "Enter the model server's address, such as http://10.0.0.5:1234."));
        }

        // The stored key was given for the stored address, and goes with it.
        next.ProtectedKey = request.Key switch
        {
            { Length: > 0 } key when key.Trim().Length > 0 => keys.Protect(key.Trim()),
            null when stored is not null && ModelClients.Origin(ModelClients.AddressOf(stored)) == origin => stored.ProtectedKey,
            _ => null,
        };
        return (next, null);
    }

    private AssistantSettingsDto Describe(AssistantSettings settings) => new(
        settings.Provider, settings.Address, keys.FromEnvironment || settings.ProtectedKey is not null, keys.FromEnvironment, keys.Refusal(settings),
        settings.Model, settings.ContextTokens, settings.DailyTokens, settings.ExcludedProjectIds, keys.Configured(settings), settings.Version);

    private ObjectResult Changed() =>
        Problem(statusCode: 409, title: "Settings changed", detail: "Someone else changed these settings. Reload them and try again.");
}
