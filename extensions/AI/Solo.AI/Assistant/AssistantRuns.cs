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
    /// <summary>How long a stopped answer gets to be kept before the next question is told to wait.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<Guid, AssistantRun> _running = new();

    /// <summary>
    /// Null when this person already has one. Asking right after stopping comes in while the stopped answer
    /// is still being kept, so one that is there gets a moment to be gone.
    /// </summary>
    public async Task<AssistantRun?> StartAsync(Guid user, Guid conversation, CancellationToken ct)
    {
        var run = new AssistantRun(conversation, () => _running.TryRemove(user, out _));
        var until = DateTimeOffset.UtcNow + Patience;
        while (_running.GetOrAdd(user, run) is var there && there != run)
        {
            if (until - DateTimeOffset.UtcNow is not { Ticks: > 0 } left || !await there.OverAsync(left, ct))
            {
                return null;
            }
        }

        return run;
    }

    /// <summary>
    /// Says something more to the answer being made. False when there is none, or it has just been finished:
    /// what was said is then a question of its own. False as well when it was meant for the answer before.
    /// </summary>
    public bool Steer(Guid user, Guid conversation, Guid? answer, string text) =>
        _running.TryGetValue(user, out var run) && run.Conversation == conversation && (answer is null || answer == run.Id) && run.Steer(text);

    /// <summary>Ends the answer being made in a conversation that is about to go, and waits until it has let go of it.</summary>
    public async Task EndAsync(Guid user, Guid conversation, CancellationToken ct)
    {
        if (_running.TryGetValue(user, out var run) && run.Conversation == conversation)
        {
            await run.Deleting.CancelAsync();
            await run.OverAsync(TimeSpan.FromSeconds(5), ct);
        }
    }
}

/// <summary>An answer being made, and what its asker has added to it meanwhile.</summary>
public sealed class AssistantRun(Guid conversation, Action over) : IDisposable
{
    private readonly Queue<string> _said = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _finished;

    public Guid Conversation => conversation;

    /// <summary>The first message of the answer, by which what is added says which answer it is for.</summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Cancelled when the conversation is deleted from somewhere else. Never disposed: whoever deletes it may
    /// be a step behind the answer's own end, and there is nothing in it to let go of.
    /// </summary>
    public CancellationTokenSource Deleting { get; } = new();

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

    /// <summary>All that has been said since it was last asked.</summary>
    public IReadOnlyList<string> Said()
    {
        lock (_gate)
        {
            var said = _said.ToList();
            _said.Clear();
            return said;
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

    public async Task<bool> OverAsync(TimeSpan patience, CancellationToken ct)
    {
        try
        {
            await _over.Task.WaitAsync(patience, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _finished = true;
        }

        over();
        _over.TrySetResult();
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
