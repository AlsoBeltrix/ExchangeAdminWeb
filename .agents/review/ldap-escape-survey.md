# LDAP filter escaping: the copies as they stand

Surveyed at `a6c7a6f3` for plan row 3.14 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row S5. One row per copy. Line
numbers are those of `a6c7a6f3`.

## 1. The escapers

Four methods escape a value for an RFC 4515 search filter. The table gives what each does per input class.

| # | Copy | How | `\` | `*` | `(` | `)` | NUL (U+0000) | Any other char (non-ASCII, control, lone surrogate) | Empty | null |
|---|---|---|---|---|---|---|---|---|---|---|
| E1 | `ProtectedPrincipalService.EscapeLdapFilter` (`Services/ProtectedPrincipalService.cs:2530`, internal static) | one pass over the chars, `switch` | `\5c` | `\2a` | `\28` | `\29` | `\00` | unchanged | `""` | `NullReferenceException` (reads `input.Length`) |
| E2 | `AdOwnershipFilter.EscapeLdapFilterValue` (`Services/SelfServiceGroups/AdOwnershipFilter.cs:23`, public static) | one pass over the chars, `switch` | `\5c` | `\2a` | `\28` | `\29` | `\00` | unchanged | `""` | `ArgumentNullException` (`ThrowIfNull`) |
| E3 | `ADAttributeEditorService.EscapeLdapFilterValue` (`Services/ADAttributeEditorService.cs:1962`, private static) | five chained `string.Replace(string, string)` (ordinal), backslash first | `\5c` | `\2a` | `\28` | `\29` | `\00` | unchanged | `""` | `NullReferenceException` |
| E4 | `PowerShellBitLockerLiveDirectorySearch.EscapeLdapFilterValue` (`Services/BitLockerLiveDirectorySearch.cs:400`, private static) | five chained `Replace(..., StringComparison.Ordinal)`, backslash first | `\5c` | `\2a` | `\28` | `\29` | `\00` | unchanged | `""` | `NullReferenceException` |

**Output: identical for every non-null string, all four.** The chained form replaces the backslash first and no
replacement text contains a character a later step replaces, so it equals the single pass. Executed, not only read: a
throwaway test (not committed) ran E1-E4 over every UTF-16 code unit U+0000 to U+FFFF alone, each one between two
letters, all 65536 in one string, the empty string, and strings that already look escaped (131078 inputs); the four
outputs were equal on every input.

**The one difference is null**: E2 throws `ArgumentNullException`, the other three `NullReferenceException` (same
throwaway test). No caller of E2 can pass null (section 2), so E2's callers get the same result from E1 for every input
they can send.

- E1: the shared escaper already; 20 call sites (section 3).
- E2: `identical to E1` for every input its callers can pass; differs on null only, which none can pass.
- E3: `identical to E1` for every input, null included.
- E4: `identical to E1` for every input, null included.

No copy is less strict than another: none lets a special character through.

## 2. Callers of E2, E3, E4 and whether null can reach them

| Caller | Value | Null possible? |
|---|---|---|
| `AdOwnershipFilter.BuildOwnedGroupsFilter` :53, `BuildGroupByNameFilter` :72, `BuildUserByIdentityFilter` :94, `BuildGroupProbeFilter` :112 | the method's argument | No: each throws `ArgumentException` on null or blank first |
| `BulkIdentityList.BuildBatchFilter` :143 | `line.Text` | No: a `Line` is built only at :100 from a trimmed, non-empty split piece |
| `Comms10kAddressResolver.BuildBatchFilter` :165 | a batch address | No: null or blank throws `ArgumentException` at :154 |
| `Comms10kMemberResolver.BuildBatchFilter` :72 | a batch DN | No: null or blank throws `ArgumentException` at :69 |
| `ConferenceRoomService` :2658 | `listAddress?.Trim() ?? ""`, refused when empty | No |
| `GroupManagementService.SearchGroupsAsync` :125 | `searchTerm` | Not by either page that calls it (`GroupManagement.razor:432`, and the M365 page calls a different service); the parameter is a non-nullable `string` |
| `GroupManagementService.BuildCycleProbeFilter` :1034-1035 | resolved target DN, resolved candidate DN | No: both are `Principal!.DistinguishedName!` of a resolved object (:689-690) |
| `GroupManagementService.BuildDirectMembershipFilter` :1053-1054 | resolved group DN, resolved member DN | No: resolved DNs (`GroupManagementService` :694, :755, :867, :892; `SelfServiceGroupService` :580, :652) |
| `GroupManagementService` :1207 | `memberIdentity.Trim()` | No: `Trim()` on null throws before the escaper in both forms |
| `GroupManagementService` :1455, :1547 | a candidate | No: candidates are added only when `!string.IsNullOrEmpty` |
| `TrueLastLogonService.BuildIdentityFilter` :193 | `samOrUpn.Trim()` | No: `Trim()` throws first |
| E3: `ADAttributeEditorService.ReadSchemaSyntaxes` :1920 | attribute names, blank ones filtered out | n/a (E3 equals E1 on null too) |
| E4: `PowerShellBitLockerLiveDirectorySearch` :58, :138 | trimmed computer name; parsed identifier value | n/a (E4 equals E1 on null too) |

`GroupManagementService.SearchGroupsAsync` is the one place where "cannot be null" rests on the callers and the type
annotation rather than on a check inside the method. Were null passed, the exception inside the search would be a
`NullReferenceException` where it was an `ArgumentNullException`; both end the search as a thrown exception.

## 3. Callers of E1 today (already on the shared escaper)

`SectionAccessGroupIdentity` :201; `ADAttributeEditorService` :1193; `ADDirectorySearchService` :405, :632, :824;
`ADEmployeeIdLookup` :110, :120; `LicensingUpdatesService` :234; `MigrationService` :418; `OperatorMembershipDirectory`
:195; `ProtectedGroupMembership` :814, :826, :831, :850; `ProtectedPrincipalIdentifierResolver` :231, :246;
`ProtectedPrincipalService` :1667, :2382; `SectionAccessGroupDirectory` :101; `SelfGrantDirectory` :174 (a private
one-line `Escape` that calls E1; not a copy of the logic).

## 4. Filters built from a value without the escaper (findings; not changed in this slice)

Every `LDAPFilter` argument and every interpolated filter string in app code and in `tools/` was read. All but the
following pass each interpolated value through E1-E4, or are constants.

| Where | Filter | Value and what bounds it |
|---|---|---|
| `Services/Comms10kService.cs:141`, `:652` | `(primaryGroupID={rid})` | `Comms10kMemberResolver.RidFromSid` (:160): returns the SID's last part only when every char is an ASCII digit, else null (the read is then refused). No special character can pass. |
| `Services/GroupManagementService.cs:535` | `(primaryGroupID={rid})` | `GroupManagementService.RidFromSid` (:1147): same rule, ASCII digits only. |
| `Services/SelfServiceGroups/SelfServiceGroupService.cs:333` | `(primaryGroupID={rid})` | `GroupManagementService.RidFromSid`: ASCII digits only. |
| `Services/DirectoryObjectVerifier.cs:568` (`VerifyFilters.AnyGuid`) | `(objectGUID=\xx\xx...)` | Not text escaping: `Guid.Parse` then each of the 16 bytes written as `\` and two hex digits. Only hex digits and backslashes it writes itself. |
| `tools/Discover-GroupMembershipDelegation.ps1:65` | `"(objectSid=$sid)"` | **Unescaped and unvalidated.** `$sid` is an ACE's identity translated to a SID string, or, when that translation fails, the raw `IdentityReference.Value` (:141-142) - an account name as the directory's ACL gives it. A name holding `(`, `)`, `*` or `\` would change the filter. A read-only discovery script run by hand; the value comes from directory ACLs, not from typed input. |

Not LDAP and so outside this survey: the Exchange `-Filter` (OPATH) strings, for example
`Components/Shared/RecipientAutocomplete.razor:148`.
