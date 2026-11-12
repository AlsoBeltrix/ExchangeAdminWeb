# Verify metadata: the copies as they stand

Surveyed at `ed587221` for plan row 3.15 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B17. Line numbers are those
of `ed587221`. Verify is the button on Admin Settings (protected principals) and on Module Config (access groups,
module admins, directory settings) that asks the directory about each stored entry. This file lists what is held more
than once around it: the description of each verified setting, the times, the summary sentences, the badge, and the
markup of the Verify bar.

## 1. The verified settings and the catalog (the audit's B17)

| # | Holder | What it holds per setting | Read by |
|---|---|---|---|
| M1 | `ModuleConfigVerifyAdapter.Settings` (`Services/ModuleConfigVerifyAdapter.cs:115-129`), twelve `ConfigVerifySetting` rows | module id, key, `Rule` (how the module checks the value), `Separator` (two rows: `,` and `;`), `ReachDisclosed` (two rows), `WarnBeforeLastEntry` (one row) | `EntriesOf` and `WithoutEntry` (the split), the adapter's lookups, `ModuleConfigVerifyActions` :133, `ModuleConfigRepository` :297 and :336, `ModuleConfig.razor` :575, :2898-2920, :2950, :2965 |
| M2 | `ModuleCatalog` config fields (`Modules/ModuleCatalog.cs` :583, :1291-1298, :1382, :1551, :1818) | `FieldType` (`AdGroup`, `OU`, `SearchBase`, `RecipientGroup`) and `ListSeparator` for the same twelve keys | the Module Config page's field editors |

What is the same: the separator of the two list settings is written in both (`,` for Migration's excluded groups, `;`
for the AD Attribute Editor's search bases). What is not: `Rule` is not `FieldType` - it names the lookup the module
runs, and the two enums only line up one to one for today's twelve rows; `ReachDisclosed` and `WarnBeforeLastEntry`
exist in M1 only.

A test holds the two together (`ModuleConfigVerifyEngineTests.TheVerifiedSettings_CarryTheirFieldTypes_AndEachKeyBelongsToOneModule`,
:240-265): each setting's separator equals its field's, each key belongs to one module, each field type is the
expected one.

Outcome: two holders, not three, and they hold different things apart from two separator characters. Not moved. Reading
the separator from the catalog would take the copy away at the cost of the adapter looking the field up on every
split; that is a design choice for the owner, not a consolidation of identical copies.

## 2. The time of a Verify

| # | Where | Input | Text | When absent |
|---|---|---|---|---|
| T1 | `AdminSettings.VerifiedAt` (`Components/Pages/AdminSettings.razor:1207`) | `VerifyReport.At` (`DateTimeOffset`) | `At.ToLocalTime().ToString("yyyy-MM-dd HH:mm")` | `""` when there is no report |
| T2 | `ModuleConfig.GroupVerifiedAt` (`Components/Pages/ModuleConfig.razor:2572`) | as T1 | as T1 | as T1 |
| T3 | `ModuleConfig.ConfigVerifiedAt` (`ModuleConfig.razor:2972`) | as T1 | as T1 | as T1 |
| T4 | `AdminSettings.razor:1320`, inside `activity.Complete(true, report.Summary(...))` | as T1 | as T1 | a report is always there |
| T5 | `ModuleConfig.razor:2727` | as T4 | as T1 | as T4 |
| T6 | `ModuleConfig.razor:3080` | as T4 | as T1 | as T4 |
| T7 | `AdminSettings.LocalTime(string)` (`AdminSettings.razor:1240-1243`) | the stored round-trip string of `VerifyLastEntry.At` | parsed (invariant culture, round-trip), then as T1 | the string as stored when it does not parse |
| T8 | `ModuleConfig.GroupVerifyLocalTime(string)` (`ModuleConfig.razor:2629-2632`) | as T7 | as T7 | as T7 |

T1 to T6: `identical` - six places format `VerifyReport.At` the same way. T7 and T8: `identical` to each other.
T7 and T8 are used only by the sentences S1 to S3 below.

## 3. The summary under the Verify button

Each pane has a method that returns one line. The branches, in order:

| Branch | `AdminSettings.VerifySummaryText` (:1225-1238) | `ModuleConfig.GroupVerifySummaryText` (:2612-2627) | `ModuleConfig.ConfigVerifySummaryText` (:2991-3004) |
|---|---|---|---|
| while verifying | "Asking Active Directory about every stored entry..." | "Asking Active Directory about every stored group..." | "Checking every stored entry..." |
| nothing stored | - | "Section access is not configured yet, so there is nothing stored to verify." (access tab only) | - |
| unsaved edits | "Save or discard this pane's changes to verify." | "Save or discard this tab's changes to verify." | "Save or discard this pane's changes to verify." |
| a report from this session | `report.Summary(at)` plus the stale-ignore count sentence | the same | the same |
| a stored last Verify | S1: `Last verified <time> by <who>: <n> entries, <n> findings, <n> ignored, <n> could not be verified.` | S2: the same sentence | S3: the same sentence |
| never verified | "Not verified yet." | "Not verified yet." | "Not verified yet." |

The methods differ in their first branches (words, and one extra branch), so the methods are not one shape. The
stored-last-Verify sentence S1, S2, S3 is: three callers, the same text built from the same `VerifyLastEntry` fields,
the time through T7 or T8. `identical`.

## 4. The badge beside an entry

| # | Where | Text and colour per finding | Tip per finding |
|---|---|---|---|
| B1 | `AdminSettings.VerifyBadgeParts` (:1150-1178) | "verified", "missing", "name changed", "not converted", "several objects", "wrong type", "could not verify", "ignored" | protection wording ("this entry protects nothing ...") |
| B2 | `ModuleConfig.GroupVerifyBadgeParts` (:2514-2540) | the same words and colours | grant wording ("this grant matches no one ..."); a second "wrong type" sentence for a value with no identifier |
| B3 | `ModuleConfig.ConfigVerifyBadgeParts` (:2909-) | the same words and colours; no "name changed" or "not converted" | per-rule wording ("the lockdown step refuses ...") with the reach note |

The word and colour pairs are the same where a finding exists in all three; the tips are different sentences for
different stores. Not moved: the tips are help text and stay as they are.

The badge element itself is written three times, character for character
(`AdminSettings.razor:1220`, `ModuleConfig.razor:2645`, `:3012`):
`<span class="badge {css} ms-1" title="{encoded tip}">{encoded text}</span>`. `identical`, three callers on two
pages. Not moved: each copy is one line, so one holder would add a method and remove nothing.

## 5. The Verify bar markup

| # | Where | Markup | Differences |
|---|---|---|---|
| V1 | `AdminSettings.razor:119-128` | `div.d-flex.flex-wrap.align-items-center.gap-2.mb-2` > `button.btn.btn-outline-success.btn-sm[type=button][title]` ("Verify" or "Verifying...") + `small.text-muted` (summary); then `div.alert.<warning or success>.py-2.px-3.small` (message) | handler `VerifyProtectedAsync`, gate `!CanVerify()`, a note paragraph between the bar and the message |
| V2 | `ModuleConfig.razor:212-221` | as V1 | handler `() => VerifyGroupsAsync(AccessStore)`, gate `!CanVerifyGroups(AccessStore)` |
| V3 | `ModuleConfig.razor:430-439` | as V1 | handler `VerifyConfigAsync`, gate `!ConfigVerifyIdle()`; a note paragraph between; followed by the last-entry removal warning |
| V4 | `ModuleConfig.razor:710-719` | as V1 | handler `() => VerifyGroupsAsync(AdminsStore)`, gate `!CanVerifyGroups(AdminsStore)` |

Four copies on two pages. Not moved: under the three-page floor.

## 6. Result

Moved, as data with three or more callers of one shape:

- the stored-last-Verify sentence (S1, S2, S3) with its time (T7, T8): one member on `VerifyLastEntry`;
- the time of a report (T1 to T6): one member on `VerifyReport`.

Not moved: the settings table against the catalog (two holders, different content), the summary methods (branches
differ), the badge tips (different sentences), the badge element (one line each), the Verify bar (two pages).

Gate identity: no control moves. Admin Settings and Module Config are not registered in `ClickGateRegistry`.
