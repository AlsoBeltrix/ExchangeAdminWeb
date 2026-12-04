namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// Whether this tab's access could not be verified for something its browser sent: once that is so, the tab takes nothing
/// more until it is reloaded. One per circuit (scoped).
/// </summary>
/// <remarks>
/// Raised by the provider, or by the gate when its own check threw, when the check made for something the browser sent on
/// an opened tab could not be made. It goes one way: nothing takes it down, and it ends with the circuit. Nothing else
/// about the tab changes with it - the session is not ended, the principal is not touched, no work is cancelled. Raising
/// it again does nothing, so a tab is audited once. <see cref="Changed"/> is raised once, when it comes up, after the
/// flag is set. The operator is told by a script call the gate makes to <see cref="ScriptFunction"/>, never by a repaint.
/// </remarks>
public sealed class CircuitAccessNotice
{
    /// <summary>What the operator is shown: one note, three sentences.</summary>
    public const string Message =
        "Access could not be verified with Active Directory just now. Reload the page to continue. "
        + "Work already started on this page may still be running, and reloading can stop it - check what it changed "
        + "before repeating it.";

    /// <summary>
    /// The name of the browser function that shows the notice and blocks the page. The root document defines it under
    /// this name (<c>Components/App.razor</c>), and the gate calls it by this name.
    /// </summary>
    public const string ScriptFunction = "showAccessUnverifiedNotice";

    private int _raised;

    /// <summary>Raised once, when the notice comes up.</summary>
    public event Action? Changed;

    /// <summary>True once the notice is up. Waits for nothing and allocates nothing.</summary>
    public bool IsRaised => Volatile.Read(ref _raised) != 0;

    /// <summary>Raises the notice; true only when it was not already up.</summary>
    public bool TryRaise()
    {
        if (Interlocked.Exchange(ref _raised, 1) != 0)
            return false;

        Changed?.Invoke();
        return true;
    }
}
