# Phase 0 review (Gemini, range 6758e796..27f53db7) - supervisor triage, 2026-11-11

Result file: `phase0-review-gemini.result.txt`. Verdict: ten of thirteen fixes hold on every path; four findings, none
HIGH or CRITICAL. Each claim was read against the code on master (06643267). Rulings are the supervisor's, not the owner's.

| ID | Grade | Ruling | Evidence read | Fix |
|---|---|---|---|---|
| F1 | MEDIUM | Confirmed. Not a regression (the callers resolved by UPN before 0.1), but the shared gate knows the Entra object id and drops it. | `ProtectedPrincipalService.ResolveCloudOnlyUserAsync` returns the Active Directory or Exchange principal as resolved by UPN; an AD principal carries no Entra object id, an Exchange one may carry a different one. | The cloud-only path stamps the checked object id on a principal that has none, and refuses (unavailable) when Exchange names a different object id. |
| F2 | MEDIUM | Confirmed. | `M365GroupManagementService.CheckProtectedAsync` passes the member label (an object id when the member was typed as one or lists no UPN or mail) as the UPN; the cloud-only path then compares rules against a GUID. | The gate takes the UPN of the object from Graph when it resolves by object id; the caller's label is used only for messages. |
| F3a | MEDIUM | Confirmed. | `IntuneDevices.razor` decides "no primary user" on a blank UPN alone; a device with a user id and a blank UPN is written with no check. | "No primary user" only when the user id is blank or all zeros AND the UPN is blank; otherwise the gate runs (by object id, UPN from Graph as F2). |
| F3b | MEDIUM | Confirmed. | An all-zeros `userId` with a real UPN is passed as an object id and refuses as unavailable; before 0.1 it resolved by UPN. | The page treats an all-zeros user id as none and resolves by UPN. |
| F4 | LOW | Known and already recorded; no change. | `GetOnPremTransportServers` reports the exception text only for a terminating error; a non-terminating one reads "no servers returned". The warning is still shown and logged, so nobody is told the whole organisation was searched. | None: `archive/findings/trace-one-server.md` line 81 already states it. |

Behaviour changes the reviewer listed under question 2 and the supervisor accepts as part of the stated fixes: MFA Reset
refuses a UPN Entra does not know before the write instead of failing in it; a Conference Rooms bulk row with no ticket
AND removed access now reports the access refusal first.

Status: F1-F3 fixed and merged at 2b4cc462 (finding `g1b-review`), with two further supervisor rulings (a user known only by object id is checked, not refused; no object id in an address field). Correction to the F2 row: only the add-by-object-id path was a gap; a member listed with no UPN or mail was refused as unavailable, not skipped. MEDIUM and LOW close on the guard proof; not resubmitted.
