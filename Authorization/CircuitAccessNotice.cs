namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// Whether this tab is showing the notice that its access could not be verified. One per circuit (scoped).
/// </summary>
/// <remarks>
/// Raised by the provider when the check made for something the browser sent on an open tab could not be made, and cleared
/// by the tab's next confirmed check. Nothing else about the tab changes with it: the session is not ended and the
/// principal is not touched. Raising a notice already up does nothing, so a tab is audited once per outage, not once per
/// click. <see cref="Changed"/> is raised outside the lock, only when the notice comes up or goes away.
/// </remarks>
public sealed class CircuitAccessNotice
{
    /// <summary>What the operator is shown: one note, three sentences.</summary>
    public const string Message =
        "Access could not be verified with Active Directory just now, so what you asked for was not carried out. "
        + "Try again in a moment. If a run was under way, check its results before retrying.";

    private readonly object _sync = new();
    private bool _raised;

    /// <summary>Raised when the notice comes up or goes away.</summary>
    public event Action? Changed;

    public bool IsRaised
    {
        get
        {
            lock (_sync)
                return _raised;
        }
    }

    /// <summary>Raises the notice; true only when it was not already up.</summary>
    public bool TryRaise()
    {
        lock (_sync)
        {
            if (_raised)
                return false;

            _raised = true;
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Takes the notice down; true only when it was up.</summary>
    public bool Clear()
    {
        lock (_sync)
        {
            if (!_raised)
                return false;

            _raised = false;
        }

        Changed?.Invoke();
        return true;
    }
}
