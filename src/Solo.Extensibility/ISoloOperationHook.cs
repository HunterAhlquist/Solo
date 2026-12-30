using Solo.Shared;

namespace Solo.Extensibility;

/// <summary>
/// Intercepts core write actions marked with <c>[SoloOperation]</c>.
/// Before hooks may veto or mutate bound arguments; After hooks run post-commit and cannot fail the operation.
/// </summary>
public interface ISoloOperationHook
{
    /// <summary>Operations this hook handles; must be declared in the manifest's <c>hooks</c> list.</summary>
    IReadOnlySet<string> Operations { get; }

    /// <summary>Execution order (ascending; ties break by extension id).</summary>
    int Order => 0;

    /// <summary>Runs after authorization and model binding, before the action body.</summary>
    ValueTask<HookOutcome> OnBeforeAsync(OperationContext context, CancellationToken ct);

    /// <summary>Runs after the action produces a result; cannot fail the committed operation.</summary>
    ValueTask OnAfterAsync(OperationResult result, CancellationToken ct) => ValueTask.CompletedTask;
}

/// <summary>Before-hook verdict returned as <see cref="Proceed"/> or a ProblemDetails <see cref="Reject"/>.</summary>
public abstract record HookOutcome
{
    private HookOutcome() { }

    public static HookOutcome Proceed { get; } = new Continue();

    /// <summary>Rejects the operation. <paramref name="status"/> should be 4xx.</summary>
    public static HookOutcome Reject(int status, string title, string detail) =>
        new Rejection(status, title, detail);

    public sealed record Continue : HookOutcome;

    public sealed record Rejection(int Status, string Title, string Detail) : HookOutcome;
}

/// <summary>What a hook is told about the call it is intercepting.</summary>
public sealed class OperationContext
{
    public required string Operation { get; init; }

    /// <summary>The signed-in caller.</summary>
    public required ExtensionCaller Caller { get; init; }

    /// <summary>
    /// Route ids resolved for this call, when present: project, board, epic,
    /// task, sub-task. A hook must not assume the entity exists — resource
    /// lookup happens inside the action, after this runs.
    /// </summary>
    public required OperationTarget Target { get; init; }

    /// <summary>
    /// The action's bound arguments by parameter name. Mutating a value here
    /// changes what the action receives; later hooks see the change.
    /// </summary>
    public required IDictionary<string, object?> Arguments { get; init; }

    /// <summary>The bound request body, when the action takes one.</summary>
    public T? Request<T>() where T : class =>
        Arguments.Values.OfType<T>().FirstOrDefault();
}

/// <summary>The outcome handed to After hooks.</summary>
public sealed class OperationResult
{
    public required string Operation { get; init; }

    public required ExtensionCaller Caller { get; init; }

    public required OperationTarget Target { get; init; }

    /// <summary>HTTP status the action produced.</summary>
    public required int StatusCode { get; init; }

    /// <summary>True when the action completed without an error status.</summary>
    public bool Succeeded => StatusCode is >= 200 and < 300;

    /// <summary>The response body the action produced, when it produced one.</summary>
    public object? Value { get; init; }
}

/// <summary>Identity and access of the caller, already resolved by core authorization.</summary>
public sealed record ExtensionCaller(
    Guid UserId,
    string? Email,
    string? DisplayName,
    bool IsSuperAdmin,
    ProjectRole? Role,
    bool IsProjectOwner);

/// <summary>Entity ids resolved from the route, any of which may be absent.</summary>
public sealed record OperationTarget(
    Guid? ProjectId = null,
    Guid? BoardId = null,
    Guid? EpicId = null,
    Guid? TaskId = null,
    Guid? SubTaskId = null);
