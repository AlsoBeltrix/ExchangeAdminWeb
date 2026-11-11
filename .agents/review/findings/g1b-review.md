# g1b-review: three gaps in the cloud-user protection gate found by the phase 0 review

**Severity**: MEDIUM (three findings, F1-F3 of `.agents/review/phase0-review-gemini.result.txt`, triaged in
`.agents/review/phase0-review-gemini.triage.md`). None is a regression of slice 0.1 except F3b.
**Status**: Fixed on branch a8a7f49a; awaiting merge
**Branch**: `fix/g1b-review` (worktree `D:\source\ExchangeAdminWeb-wt\g1b-review`, from master 35ab104f)
**Commit**: c7e017b2 (F1), 547e97ae (F2), 898730d6 (F3), a8a7f49a (versions) | **Implementer**: Claude (supervised agent)
**Reviewer**: Gemini (range 6758e796..27f53db7); supervisor triage 2026-11-11
**Plan**: follow-up to `docs/SharedPiecesAndSlop-Plan.md` slice 0.1 (finding `g1b.md`)

## What was wrong (master 35ab104f)

- **F1** `ProtectedPrincipalService.ResolveCloudOnlyUserAsync` returned whatever Active Directory or Exchange resolved the
  UPN to, as it was. A principal from Active Directory carries no Entra object id, and one from Exchange carries
  Exchange's `ExternalDirectoryObjectId`, blank or not, checked against nothing. So the object id the gate was asked
  about was dropped: a legacy exclusion naming that id did not match, and a recipient Exchange names under a different
  object id was checked in place of the object written.
- **F2** The cloud-only path resolved and compared rules by the caller's string. M365 Group Management passes the typed
  member string, which is the object id when the member was typed as one: a cloud-only user protected by its UPN or
  address was then compared as a GUID and not matched. The SID source read the user by object id and did not ask for
  its UPN.
- **F3** `IntuneDevices.razor` `ExecuteActionAsync` decided "no primary user" on a blank UPN alone, so a device with a
  user id and a blank UPN was written with no check (a). An all-zero `userId` with a real UPN was passed as an object
  id and refused as unavailable, where before slice 0.1 it resolved by UPN (b).

## What was fixed

- **F1** On the cloud-only path a resolved principal with no Entra object id takes the checked object id. One whose
  Entra object id is a different id is refused as unavailable and logged (warning, both ids). Compared as GUIDs, so case
  and form do not matter. Statuses other than Resolved pass through as before.
- **F2** `OnPremisesSidAnswer` carries `UserPrincipalName`; `GraphOnPremisesSidSource.ReadAsync` (by object id) selects
  `userPrincipalName` in the request it already makes (no second Graph call). `ResolveCloudUserAsync` hands the
  cloud-only path Graph's UPN when Graph gave one; the caller's string only when Graph gave none and it is not a GUID;
  otherwise nothing, and the unresolved principal then carries the object id, an empty UPN and no address, and neither
  directory is asked. `M365GroupManagementService` is unchanged: its label still words its messages and logs.
- **F3** The page reads the device's user id through `IntuneDeviceService.IsUnsetEntraId` (blank or the all-zero GUID
  is none; `IsUsableEntraDeviceId` now uses the same rule, so there is one copy). "No primary user" needs no user id
  AND a blank UPN. A user id with a blank UPN goes through the gate by that id, which is also its label (F2 supplies
  the UPN). No user id with a UPN goes through the gate by UPN.

## Behaviour that changes (for the owner)

- A cloud-only user Exchange knows under another Entra object id than the one being written is now refused
  ("unavailable" in each module's own words); before, it was checked as that other recipient and normally proceeded.
- The by-object-id Graph read asks for one more property (`userPrincipalName`); `User.Read.All` already covers it.
  The same request serves the Exchange write-target path, which ignores the new field.
- A cloud-only user whose label differs from the UPN Graph gives is resolved in Active Directory and Exchange by
  Graph's UPN, not by the label.
- Intune Devices: a device with a user id and no UPN is now checked (refused if protected, unavailable if Graph cannot
  be read or the id is not a GUID); it used to proceed unchecked. A device with an all-zero user id and a UPN is checked
  by UPN instead of being refused as unavailable.

## Left alone, and why

- The SID-bound path of `ResolveCloudUserAsync` (`Services/ProtectedPrincipalService.cs`, the `address` fallback
  before `SelectSidObject`) still falls back to the caller's string when the bound account has no mail, so a GUID label
  can still reach `PrimarySmtpAddress` of a bound principal. The account's SID, DN, sAMAccountName and its own UPN are
  carried, so user, group, OU and pattern rules apply; only a legacy exclusion by an address the account does not carry
  in `mail` could miss. Outside the brief's three fixes (which name the cloud-only path); reported for a ruling.
- M365 remove of a member the listing gives no UPN or mail for: the review said the service labels it by object id.
  It does not: `RemoveDirectoryObjectAsync` passes the blank string and `ForCloudUserAsync` refuses a blank UPN as
  unavailable. Fail closed, so not a protection gap; such a user member cannot be removed. Not changed.
- `ForCloudUserAsync` still refuses a blank UPN whatever the object id (pinned by
  `ABlankUpn_Refuses_AsUnavailable_AskingNothing`); Intune passes the user id as the label instead.
- The by-UPN read (`ReadByUserPrincipalNameAsync`) is unchanged: the UPN it was asked by is the name.
- No page text, help or README wording changed: no refusal has new words, and the README's "A cloud-only user is checked
  by its address and object id" still holds.

## Tests

New, 29 (9060 to 9089):

- `CloudUserProtectionTests` +7: `ACloudOnlyUserExchangeNamesUnderAnotherObjectId_Refuses_AsUnavailable`,
  `ACloudOnlyUserExchangeGivesNoObjectIdFor_IsStillRefusedByALegacyExclusionOfItsObjectId`,
  `ACloudOnlyUserWhoseNameAnAccountInTheDefaultDomainCarries_IsStillRefusedByALegacyExclusionOfItsObjectId` (F1);
  `ACloudOnlyUserLabelledByItsObjectId_IsCheckedByTheUpnGraphGives_SoAnExclusionOfThatUpnRefuses`,
  `ACloudOnlyUserLabelledByAnotherName_IsCheckedByTheUpnGraphGives_AndResolvedByIt`,
  `ACloudOnlyUserWithNoUpnFromGraph_LabelledByItsObjectId_IsCheckedByItsObjectIdAlone`,
  `ACloudOnlyUserWithNoUpnFromGraph_AndNoRuleNamingIt_Proceeds` (F2).
- `GraphOnPremisesSidSourceTests` +6: `AReadByObjectId_CarriesTheUpnGraphGivesForTheUser_InTheSameRequest` (six cases).
- `CloudUserProtectionCallerTests` +9: `M365_AddingACloudOnlyUserByObjectId_ChecksItByTheUpnGraphGives_AndRefusesTheOneExcludedByUpn`
  (F2); five Intune tests through the compiled page handler, eight cases (F3).
- `IntuneDeviceServiceTests` +7: `IsUnsetEntraId_OnlyAbsentBlankOrAllZeros_IsNone`.

Adjusted, not deleted: `ACloudOnlyUserExchangeKnows_IsCheckedAsTheCloudOnlyRecipient_AndProceeds` (its Exchange
stand-in gave another object id, which F1 now refuses; it gives the same id in upper case); the pinned request path in
`AReportedSid_IsReturnedCanonical...`; the needle of the source scan
`IntuneDevices_ExecuteAction_DeviceWithNoPrimaryUserIsDeterminateNotFailClosed` (the branch condition changed). The
stand-in SID source in `ExchangeWriteHarness` gained `GraphUpns`.

## Guard proof (fix reverted, targeted run, restored)

| Reverted | Failed | Tests that failed |
|---|---|---|
| F1: `ProtectedPrincipalService.cs` to master | 3 of 26 | the three F1 tests: "Expected: Protected / Actual: None" (twice), "Expected: Unavailable / Actual: None" |
| F2: the cloud-only path given the caller's string; the select and the UPN read dropped from the source | 7 of 81 | the two UPN-carrying cases of the source theory ("Expected: jo@contoso.test / Actual: null"), the pinned path, the M365 test ("Failed to add 6a1d0c4e-..." in place of the refusal), and three of the four F2 gate tests ("Expected: Protected / Actual: None"; UPN "6A1D0C4E-..." where "" was expected) |
| F3: the page's three lines to master | 5 of 23 | both blank-UPN cases, the cloud-only case and the not-a-GUID case ("Expected: 0 / Actual: 1" writes), the all-zero id with a UPN (refusal did not start "The primary user of this device is a protected principal.") |

Not biting by design (pass both ways): `ACloudOnlyUserWithNoUpnFromGraph_AndNoRuleNamingIt_Proceeds`, the four null-UPN
cases of the source theory, the blank-id case of `IntuneDevices_NoUserId_WithAUpnListed...`,
`IntuneDevices_NoUserIdAndNoUpn_...` (both cases) and `IsUnsetEntraId_...` (a new member; without it nothing compiles).

## Versions

Base app 2.36.7 to 2.36.8; Intune Devices 1.6.5 to 1.6.6; M365 Group Management 1.9.5 to 1.9.6. No other module's page or
service file changed.
