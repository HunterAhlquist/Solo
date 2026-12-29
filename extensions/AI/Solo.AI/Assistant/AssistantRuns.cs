using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>Who has an answer running. One each: two at once would spend the same limit twice before either is counted.</summary>
public sealed class AssistantRuns
{
    private readonly ConcurrentDictionary<Guid, AssistantRun> _running = new();

    /// <summary>Null when this person already has one.</summary>
    public AssistantRun? Start(Guid user, Guid conversation)
    {
        var run = new AssistantRun(conversation, () => _running.TryRemove(user, out _));
        return _running.TryAdd(user, run) ? run : null;
    }

    /// <summary>
    /// Says something more to the answer being made. False when there is none, or it has just been finished:
    /// what was said is then a question of its own.
    /// </summary>
    public bool Steer(Guid user, Guid conversation, string text) =>
        _running.TryGetValue(user, out var run) && run.Conversation == conversation && run.Steer(text);
}

/// <summary>An answer being made, and what its asker has added to it meanwhile.</summary>
public sealed class AssistantRun(Guid conversation, Action over) : IDisposable
{
    private readonly Queue<string> _said = new();
    private readonly Lock _gate = new();
    private bool _finished;

    public Guid Conversation => conversation;

    public bool Steer(string text)
    {
        lock (_gate)
        {
            if (!_finished)
            {
                _said.Enqueue(text);
            }

            return !_finished;
        }
    }

    public string? Next()
    {
        lock (_gate)
        {
            return _said.TryDequeue(out var text) ? text : null;
        }
    }

    /// <summary>
    /// Ends it, unless something has been said that it hasn't heard. Asked and answered in one step, so that
    /// nothing is accepted by an answer that is already over.
    /// </summary>
    public bool Finish()
    {
        lock (_gate)
        {
            return _finished = _said.Count == 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _finished = true;
        }

        over();
    }
}

/// <summary>Deletes conversations nobody has been back to for 90 days. They are notes on the way to an answer, not records.</summary>
public sealed class AssistantCleaner(IServiceScopeFactory scopes, ILogger<AssistantCleaner> logger) : BackgroundService
{
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        try
        {
            // Not at once: the host migrates the schema as it starts.
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var before = DateTimeOffset.UtcNow - Kept;
                    await scope.ServiceProvider.GetRequiredService<McpDbContext>().AssistantConversations
                        .Where(c => c.LastMessageAt < before).ExecuteDeleteAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Couldn't delete old Assistant conversations; it will be tried again.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
