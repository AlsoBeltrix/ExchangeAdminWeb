# Graph user lookups and OData filter/URL builders

Surveyed at `29a935f7` (master `01432904` merged in) for plan row 3.13, ledger row B13, before any code changed. Line
numbers are those of `29a935f7`. Request strings are given for E1 and E2, the pair that moved, from executed tests; the
other rows are read from the source and their strings were not computed.

## Escapers

| # | Copy | What it does |
|---|---|---|
| E1 | `DefenderEndpointDeviceService.ODataStringLiteral` (`:1745`, internal static) | value only: quote doubled, then `Uri.EscapeDataString`, wrapped in literal quotes |
| E2 | `IntuneDeviceService.ODataStringLiteral` (`:617`, private static) | the same expression as E1; identical output (section below) |
| E3 | `IntuneDeviceService.EscapeODataLiteral` (`:620`) | quote doubling only |
| E4 | `RiskyUsersService.EscapeODataLiteral` (`:396`) | quote doubling only; the caller (`:80`) escapes the whole filter |
| E5 | inline, `M365GroupManagementService.cs:46` and `:316` | quote doubling; the whole filter escaped (`:47`, `:320`) |
| E6 | inline, `CloudSignInService.UpnFilter` (`:258`) | trim, lower-case, quote doubling; the whole filter escaped (`:237`, `:247`) |

E1 and E2 are the only pair that can share a value-only escaper with the request unchanged. E4-E6 send the whole filter
percent-encoded (quotes as `%27`, parentheses, commas); moving them to the value-only form changes the bytes on the
wire, which is the live check the plan asks for. Not to be moved here.

## Built without percent-escaping, or with weaker escaping (findings, not fixed)

- `Services/IntuneDeviceService.cs:361` `EntraDeviceEndpoint`: quote doubling only, no percent-escape, in a URL path
  key. It has one caller (`:391`), which refuses a value that is not a
  usable GUID first (`IsUsableEntraDeviceId`, `:386`), so nothing but a GUID reaches it today.
- `Services/MfaResetService.cs:121-127`: `method.Id` goes into the path unescaped. It is an id Graph returned, not
  typed text.
- `Services/M365GroupManagementService.cs:424-425`: a next-page link from Graph, used after stripping the base URL.
- Not OData, noted only: `Components/Shared/RecipientAutocomplete.razor:124` builds an Exchange `-Filter` by quote
  doubling.

Everything else found puts typed or returned text through `Uri.EscapeDataString` (path segments) or one of E1-E6.
`GraphOnPremisesSidSource.cs:132`, `:146` format a parsed `Guid`.

## User lookups

| # | Where | Request | Not found | Other failure |
|---|---|---|---|---|
| L1 | `CloudPasswordResetService.cs:372` | `/users/{escaped, not trimmed}?$select=id,displayName,userPrincipalName,accountEnabled,onPremisesSyncEnabled,userType,employeeId` | refusal `GraphReadFailed` with the status | the same refusal |
| L2 | `EmergencyDisableService.cs:504` | `/users/{escaped}?$select=accountEnabled,onPremisesSyncEnabled`, status not read | throws "Graph API returned non-success reading user state." | the same throw |
| L3 | `GraphOnPremisesSidSource.cs:155` | `/users/{escaped, trimmed}?$select=id,onPremisesSecurityIdentifier,onPremisesSyncEnabled` | not answered, `UserNotFound` set | not answered; 401/403 drops the client |
| L4 | `M365GroupManagementService.cs:278` | `/users/{escaped, trimmed}?$select=id`; a GUID is passed through with no request | 404 with an `@` goes to L5; else "'x' was not found in the directory." | 403 names User.Read.All; else status text |
| L5 | `M365GroupManagementService.cs:316-320` | `/users?$filter={whole filter escaped}&$select=id&$count=true&$top=10`, ConsistencyLevel eventual | names the address | more than one refuses with the count |
| L6 | `M365GroupManagementService.cs:183` | `/users/{escaped object id}?$select=id` | "not a user", proceeds | any other status blocks |
| L7 | `RiskyUsersService.cs:186` | `/users/{escaped, trimmed}?$select=id` | `NoSuchUser` | throws the module's directory failure; a 200 with no id throws |
| L8 | `CloudSignInService.cs:237` | `/users?$filter={whole filter escaped}&$select=userPrincipalName,signInActivity` (another client type) | not yet read | not yet read |
| L9 | `MfaResetService.cs:24` | `/users/{escaped}/authentication/methods` (not a lookup of the user itself) | throws with the status | the same throw |

L4 and L7 send the same request for the same text; nothing else matches, and no two copies handle not found or failure
the same way. No lookup moved: a shared one would have to pick a rule for not found and for failure. The escaper pair E1/E2 moved.

## E1 and E2: the requests for one sample value

Sample value: `O'Brien #1+a b%c` followed by U+00E9 - an apostrophe, a hash, a plus, a space, a percent sign and a
letter outside ASCII. Both escapers turn it into `'O%27%27Brien%20%231%2Ba%20b%25c%C3%A9'`.

| Caller | Request |
|---|---|
| Defender, `BuildMachinesUrl` with the value as OS platform and as device-name prefix, top 10 | `/api/machines?$filter=osPlatform%20eq%20'O%27%27Brien%20%231%2Ba%20b%25c%C3%A9'%20and%20startswith(computerDnsName,'O%27%27Brien%20%231%2Ba%20b%25c%C3%A9')&$top=10` |
| Intune, `BuildDeviceNameSearchUrl`, top 25 | `/deviceManagement/managedDevices?$top=25&$select=<SelectFields>&$filter=startswith(deviceName,'O%27%27Brien%20%231%2Ba%20b%25c%C3%A9')` |
| Intune, `BuildUserPrincipalNameSearchUrl`, top 25 | the same with `startswith(userPrincipalName,'...')` |
| Intune, `BuildSerialNumberSearchUrl`, top 25 | the same with `serialNumber%20eq%20'...'` |

`ODataLiteralTests` holds these strings whole. They passed against the two private escapers before either caller was
moved, and pass unchanged after. Neither builder has a not-found or failure path of its own; the callers' handling of
the response is untouched.
