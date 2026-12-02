using System.Collections;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The directory a local PowerShell session reads and writes for both group modules' membership writes, as the directory
/// holds it: each object by its objectGUID with the distinguished name it has now - a rename or a move changes the name
/// and nothing else - each group's members linked by object, so a member renamed stays a member, and one writable
/// controller located for the domain. Every call is announced as it is taken, with the server it named.
/// </summary>
/// <remarks>
/// It answers every form a write or a read can take - an object named by its objectGUID or by its distinguished name,
/// a member value or a filter naming the member either way - as the directory would, so a test tells the forms apart
/// only by what the directory holds when the call is made.
/// </remarks>
public sealed class MembershipDirectoryStandIn
{
    public const string LocateCall = "directory: locate a writable controller";
    public const string ObjectReadCall = "directory: read an object by its identity";
    public const string GroupReadCall = "directory: read the group";
    public const string DaclCall = "directory: read the group DACL";
    public const string MembershipCall = "directory: read the membership";
    public const string CycleCall = "directory: probe for a nesting cycle";
    public const string WriteCall = "directory: write the membership";
    public const string CallerReadCall = "directory: read the caller";

    /// <summary>The controller the locator names.</summary>
    public const string Controller = "dc1.contoso.test";

    /// <summary>The SID a DACL grants member-write to when its group grants nobody the caller is.</summary>
    private const string SomeoneElse = "S-1-5-21-9-9-9-9";

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Entry> _objects = [];
    private readonly HashSet<(Guid Target, Guid Candidate)> _contains = [];

    private sealed class Entry(string dn, bool isGroup, bool grantsCaller)
    {
        public string Dn { get; set; } = dn;

        public bool IsGroup { get; } = isGroup;

        public bool Readable { get; set; } = true;

        public bool GrantsCaller { get; set; } = grantsCaller;

        public HashSet<Guid> Members { get; } = [];
    }

    public MembershipDirectoryStandIn(string callerSid = "S-1-5-21-1000-2000-3000-1001") => CallerSid = callerSid;

    /// <summary>The signed-in caller Self-Service Groups reads; its DACL grants are to this SID.</summary>
    public string CallerSid { get; }

    public string CallerDn { get; } = "CN=Owner,OU=Users,DC=contoso,DC=test";

    /// <summary>The locator's failure, as its command's error; null, the default, names <see cref="Controller"/>.</summary>
    public string? LocatorFailure { get; set; }

    public bool WritesFail { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>Each call, with the server it named (the domain asked for, for the locator); null where it named none.</summary>
    public List<(string Call, string? Server)> Served { get; } = [];

    public List<string> WrittenIdentities { get; } = [];

    /// <summary>Each member value a write carried, as it carried it.</summary>
    public List<string?> WrittenMembers { get; } = [];

    public event Action<string>? Seen;

    public void Add(Guid id, string dn, bool isGroup = false, bool grantsCaller = true)
    {
        lock (_lock)
            _objects[id] = new Entry(dn, isGroup, grantsCaller);
    }

    public string DnOf(Guid id)
    {
        lock (_lock)
            return _objects[id].Dn;
    }

    /// <summary>A rename or a move: the object keeps its objectGUID and its memberships, and has a new name.</summary>
    public void Move(Guid id, string newDn)
    {
        lock (_lock)
            _objects[id].Dn = newDn;
    }

    /// <summary>Whether the object is there to be read: false is a deleted object, or one out of reach.</summary>
    public void SetReadable(Guid id, bool readable)
    {
        lock (_lock)
            _objects[id].Readable = readable;
    }

    public void SetGrantsCaller(Guid group, bool grants)
    {
        lock (_lock)
            _objects[group].GrantsCaller = grants;
    }

    public void AddMember(Guid group, Guid member)
    {
        lock (_lock)
            _objects[group].Members.Add(member);
    }

    public bool HasMember(Guid group, Guid member)
    {
        lock (_lock)
            return _objects[group].Members.Contains(member);
    }

    /// <summary><paramref name="candidate"/> already contains <paramref name="target"/>, directly or through nesting.</summary>
    public void Contains(Guid candidate, Guid target)
    {
        lock (_lock)
            _contains.Add((target, candidate));
    }

    public void Record(string call, object? server)
    {
        lock (_lock)
        {
            Calls.Add(call);
            Served.Add((call, server?.ToString()));
        }
        Seen?.Invoke(call);
    }

    /// <summary>The servers named by the calls made after the controller was located.</summary>
    public List<string?> ServersAfterLocation()
    {
        lock (_lock)
        {
            var located = Served.FindIndex(s => s.Call == LocateCall);
            return located < 0 ? [] : Served.Skip(located + 1).Select(s => s.Server).ToList();
        }
    }

    // ---- what the session's functions ask --------------------------------------------------------------------------

    /// <summary>The object an identity names now - its objectGUID, or the name it has now - as a read returns it; null when none.</summary>
    public Hashtable? Read(string identity)
    {
        lock (_lock)
        {
            var found = Find(identity);
            if (found is not { } hit || !hit.Entry.Readable)
                return null;
            return new Hashtable
            {
                ["DistinguishedName"] = hit.Entry.Dn,
                ["ObjectGUID"] = hit.Id.ToString(),
                ["ObjectClass"] = hit.Entry.IsGroup ? "group" : "user",
                ["Name"] = ProtectedPrincipalService.ExtractCnFromDn(hit.Entry.Dn) ?? hit.Entry.Dn,
                ["GroupCategory"] = "Security",
            };
        }
    }

    /// <summary>Whether the DACL of the group an identity names now grants the caller member-write; null when there is no such group.</summary>
    public string? DaclTrustee(string identity)
    {
        lock (_lock)
        {
            var found = Find(identity);
            if (found is not { } hit || !hit.Entry.Readable)
                return null;
            return hit.Entry.GrantsCaller ? CallerSid : SomeoneElse;
        }
    }

    /// <summary>
    /// A membership search: based at one group (by its objectGUID or its name, base scope) or across the directory, with
    /// a filter naming the group and the member. The answer: <c>Error</c> for a base that is not there, otherwise
    /// <c>Row</c> when the group holds the member.
    /// </summary>
    public Hashtable Membership(string searchBase, string filter)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(searchBase))
            {
                if (Find(BaseIdentity(searchBase)) is not { } based || !based.Entry.Readable)
                    return new Hashtable { ["Error"] = $"Directory object not found: '{searchBase}' (stand-in)." };
                return based.Entry.Members.Any(member => MemberFilterNames(filter, member))
                    ? new Hashtable { ["Row"] = Row(based) }
                    : [];
            }

            foreach (var (id, group) in _objects.Where(o => o.Value.IsGroup && o.Value.Readable))
            {
                foreach (var member in group.Members)
                {
                    var memberDn = _objects[member].Dn;
                    if (filter == GroupManagementService.BuildDirectMembershipFilter(id, member)
                        || filter == GroupManagementService.BuildDirectMembershipFilter(id, memberDn)
                        || filter == GroupManagementService.BuildDirectMembershipFilter(group.Dn, memberDn))
                        return new Hashtable { ["Row"] = Row((id, group)) };
                }
            }
            return [];
        }
    }

    /// <summary>Whether a cycle probe's filter finds its target inside its candidate.</summary>
    public bool Cycle(string filter)
    {
        lock (_lock)
        {
            return _contains.Any(pair =>
                _objects[pair.Target].Readable
                && (filter == GroupManagementService.BuildCycleProbeFilter(pair.Target, pair.Candidate)
                    || filter == GroupManagementService.BuildCycleProbeFilter(_objects[pair.Target].Dn, _objects[pair.Candidate].Dn)));
        }
    }

    /// <summary>A membership write to the group an identity names now: null when it took, otherwise the directory's error.</summary>
    public string? Write(string identity, Hashtable? add, Hashtable? remove)
    {
        lock (_lock)
        {
            var value = (add ?? remove)?["member"]?.ToString();
            WrittenIdentities.Add(identity);
            WrittenMembers.Add(value);
            if (WritesFail)
                return "The server is unwilling to process the request (stand-in).";
            if (Find(identity) is not { } group || !group.Entry.Readable)
                return $"Directory object not found: '{identity}' (stand-in).";
            if (value is null || MemberValueNames(value) is not { } member)
                return $"The name reference is invalid: '{value}' (stand-in).";
            if (add is not null)
                group.Entry.Members.Add(member);
            else if (!group.Entry.Members.Remove(member))
                return "The specified value does not exist (stand-in).";
            return null;
        }
    }

    // ---- the session -----------------------------------------------------------------------------------------------

    public Runspace Session()
    {
        var state = InitialSessionState.CreateDefault();
        state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "no autoloading"));
        state.Variables.Add(new SessionStateVariableEntry("Dir", this, "the stand-in directory"));
        state.Commands.Add(new SessionStateFunctionEntry("Import-Module", "[CmdletBinding()] param($Name)"));
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADDomainController", $$"""
            [CmdletBinding()] param([switch]$Discover, $Service, [switch]$Writable, [switch]$ForceDiscover, $DomainName)
            $global:Dir.Record('{{LocateCall}}', $DomainName)
            if ($global:Dir.LocatorFailure) { Write-Error $global:Dir.LocatorFailure; return }
            [pscustomobject]@{ HostName = '{{Controller}}' }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADUser", $$"""
            [CmdletBinding()] param($Identity, $Credential, $Server)
            $global:Dir.Record('{{CallerReadCall}}', $Server)
            if ("$Identity" -eq $global:Dir.CallerSid) { [pscustomobject]@{ DistinguishedName = $global:Dir.CallerDn } }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADObject", $$"""
            [CmdletBinding()] param($Identity, $LDAPFilter, $SearchBase, $SearchScope, $Credential, $Server, $Properties)
            if ($PSBoundParameters.ContainsKey('Identity')) {
                $global:Dir.Record('{{ObjectReadCall}}', $Server)
                $found = $global:Dir.Read("$Identity")
                if ($null -ne $found) { [pscustomobject]$found } else { Write-Error "Cannot find an object with identity: '$Identity' (stand-in)." }
                return
            }
            $global:Dir.Record('{{MembershipCall}}', $Server)
            $answer = $global:Dir.Membership("$SearchBase", "$LDAPFilter")
            if ($answer.Error) { Write-Error $answer.Error; return }
            if ($answer.Row) { [pscustomobject]$answer.Row }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADGroup", $$"""
            [CmdletBinding()] param($Identity, $LDAPFilter, $Properties, $Credential, $Server)
            if ($PSBoundParameters.ContainsKey('LDAPFilter')) {
                $global:Dir.Record('{{CycleCall}}', $Server)
                if ($global:Dir.Cycle("$LDAPFilter")) { [pscustomobject]@{ DistinguishedName = 'the candidate' } }
                return
            }
            if ($Properties -contains 'nTSecurityDescriptor') {
                $global:Dir.Record('{{DaclCall}}', $Server)
                $trustee = $global:Dir.DaclTrustee("$Identity")
                if ($null -eq $trustee) { Write-Error "Cannot find an object with identity: '$Identity' (stand-in)."; return }
                $sd = [pscustomobject]@{ Trustee = $trustee }
                $sd | Add-Member -MemberType ScriptMethod -Name GetAccessRules -Value {
                    param($includeExplicit, $includeInherited, $targetType)
                    [pscustomobject]@{
                        AccessControlType = 'Allow'; ActiveDirectoryRights = 32; ObjectType = [guid]'bf9679c0-0de6-11d0-a285-00aa003049e2'
                        IdentityReference = [pscustomobject]@{ Value = $this.Trustee }; IsInherited = $false; PropagationFlags = 0
                    }
                }
                [pscustomobject]@{ DistinguishedName = $global:Dir.Read("$Identity").DistinguishedName; nTSecurityDescriptor = $sd }
                return
            }
            $global:Dir.Record('{{GroupReadCall}}', $Server)
            $found = $global:Dir.Read("$Identity")
            if ($null -ne $found) { [pscustomobject]$found } else { Write-Error "Cannot find an object with identity: '$Identity' (stand-in)." }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Set-ADGroup", $$"""
            [CmdletBinding()] param($Identity, $Add, $Remove, $Credential, $Server, $Confirm)
            $global:Dir.Record('{{WriteCall}}', $Server)
            $failure = $global:Dir.Write("$Identity", $Add, $Remove)
            if ($failure) { Write-Error $failure }
            """));
        return RunspaceFactory.CreateRunspace(state);
    }

    // ---- reading names ---------------------------------------------------------------------------------------------

    private (Guid Id, Entry Entry)? Find(string identity)
    {
        if (Guid.TryParse(identity, out var id))
            return _objects.TryGetValue(id, out var byId) ? (id, byId) : null;
        foreach (var (key, entry) in _objects)
        {
            if (string.Equals(entry.Dn, identity, StringComparison.OrdinalIgnoreCase))
                return (key, entry);
        }
        return null;
    }

    private static string BaseIdentity(string searchBase) =>
        searchBase.StartsWith("<GUID=", StringComparison.OrdinalIgnoreCase) && searchBase.EndsWith('>')
            ? searchBase[6..^1]
            : searchBase;

    // A member value names an object by its objectGUID (<GUID=...>) or by the name it has now.
    private Guid? MemberValueNames(string value)
    {
        if (value.StartsWith("<GUID=", StringComparison.OrdinalIgnoreCase) && value.EndsWith('>'))
            return Guid.TryParse(value[6..^1], out var id) && _objects.ContainsKey(id) ? id : null;
        return Find(value) is { } hit && !Guid.TryParse(value, out _) ? hit.Id : null;
    }

    private bool MemberFilterNames(string filter, Guid member) =>
        filter == $"(member=<GUID={member}>)"
        || filter == $"(member={ProtectedPrincipalService.EscapeLdapFilter(_objects[member].Dn)})";

    private static Hashtable Row((Guid Id, Entry Entry) hit) => new()
    {
        ["DistinguishedName"] = hit.Entry.Dn,
        ["ObjectGUID"] = hit.Id.ToString(),
    };
}
