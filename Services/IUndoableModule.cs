namespace ExchangeAdminWeb.Services;

public sealed record UndoPreview(
    bool CanUndo,
    string? Error,
    string Module,
    string Action,
    string Target,
    string? OriginalOperationId,
    List<UndoPreviewChange>? Changes,
    bool HasConflict,
    string? ConflictDetail);

public sealed record UndoPreviewChange(
    string Field,
    string? CurrentValue,
    string? ExpectedValue,
    string? RevertToValue,
    bool IsConflict);

public sealed record UndoResult(bool Success, string? Error, string? ReversalOperationId);

/// <summary>
/// The caller's answer to an undo's authorization re-check, asked by the module immediately before it writes: the
/// operator as the circuit holds them now and a way to ask what they hold now, or the refusal. The caller answers
/// for its own permissions; whatever of the module's own the reversal was allowed on, the module asks again
/// through <see cref="Holds"/>.
/// </summary>
/// <param name="Operator">The operator as read afresh for this answer; null with a refusal.</param>
/// <param name="Holds">Whether that operator holds the policy named, asked when called; null with a refusal.</param>
/// <param name="Refusal">Null while the caller's own permissions still hold, otherwise what the operator is shown.</param>
public sealed record UndoAuthority(
    System.Security.Claims.ClaimsPrincipal? Operator, Func<string, Task<bool>>? Holds, string? Refusal = null)
{
    /// <summary>The caller's own permissions hold, and the answer carries the operator and the way to ask.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Operator), nameof(Holds))]
    public bool Granted => Refusal is null && Operator is not null && Holds is not null;

    /// <summary>The caller's own permissions are no longer held.</summary>
    public static UndoAuthority Refused(string refusal) => new(null, null, refusal);
}

public interface IUndoableModule
{
    string ModuleId { get; }
    bool CanUndo(Dictionary<string, object?> auditEvent);
    /// <param name="actingUser">
    /// The operator viewing the preview. REQUIRED, and it exists for the protected-principal
    /// servicer decision: a preview that refuses what execute would allow makes an authorised
    /// servicer's override unreachable, because they never get an Undo button to press (pps-2).
    /// Preview and execute must reach the SAME decision, so both take the principal. Null refuses,
    /// exactly as it does at execute.
    /// </param>
    Task<UndoPreview> PreviewUndoAsync(Dictionary<string, object?> auditEvent, System.Security.Claims.ClaimsPrincipal? actingUser);

    /// <param name="reauthorize">
    /// The caller's authorization re-check, which the module asks as the last thing awaited before it sends the
    /// reversal's write: the operator as they are then, with a way to ask what they hold, or the refusal the
    /// operator is shown. The module asks again, of that answer, everything of its own the reversal was allowed
    /// on. REQUIRED: a module handed none, or one that throws, refuses and writes nothing.
    /// </param>
    Task<UndoResult> ExecuteUndoAsync(Dictionary<string, object?> auditEvent, string performedBy, string ip, string ticket, System.Security.Claims.ClaimsPrincipal? actingUser, Func<Task<UndoAuthority>>? reauthorize);

    /// <summary>
    /// Records an undo of <paramref name="auditEvent"/> that the caller refused before calling
    /// <see cref="ExecuteUndoAsync"/>, as this module's own refused-undo record (aud-a28l). Never throws.
    /// </summary>
    /// <remarks>
    /// The Admin Event Log re-checks the operator's authorization before it hands an undo to its module,
    /// and that refusal used to leave no record: the module never saw the attempt, and the page holds the
    /// module only through this interface. It is a member here so the record is written in the module's
    /// own shape, beside the refusals ExecuteUndoAsync records, and so a module added later cannot leave
    /// the page's refusals unrecorded by omission. It must not throw: a failed audit write is logged, and
    /// the operator is still shown the refusal rather than whatever the page's catch would say.
    /// </remarks>
    void LogUndoRefused(Dictionary<string, object?> auditEvent, string performedBy, string ip, string ticket, string refusedAt, string reason);
}
