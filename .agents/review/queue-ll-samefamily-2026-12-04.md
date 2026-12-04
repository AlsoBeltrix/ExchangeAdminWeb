# Package LL (Conference Rooms: an empty mail tip setting always means no mail tip), merge 3fe87386 - same-family review, verbatim

Reviewer: a fresh Claude agent on Fable 5.2 (the author was Opus 5.5), read-only, blind; base 25ef9b63 .. head 3fe87386; 2026-12-04; one general pass. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompt: the session scratchpad's `codex\qll-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

REVIEW - range 25ef9b636ebf40b9c68a8f740a1b37dd1e67e5a0 .. 3fe87386ce08face97de1c066ce1579c25822a0e
Conference Rooms 2.22.18: an empty Restricted or Executive mail tip setting always means no mail tip

CAPABILITY PROOF
(1) AGENTS.md at the head (git show 3fe87386:AGENTS.md): first heading is "# Agent Guidance".
(2) git rev-parse 3fe87386 prints 3fe87386ce08face97de1c066ce1579c25822a0e.

HOW THIS WAS DONE
Read-only. Read with git diff / git show / Grep / Read. No build, test or script was run, so every statement about
what a test does is from reading it, not from running it. The working tree's HEAD (8c440e88) differs from the review
head only in .agents/state.md and .agents/token-log.md, which I did not open; every source, test and README line
quoted below is therefore the head's. The range changes four files and nothing else (numstat: tests 64/1,
ModuleCatalog 3/3, README 3/3, ConferenceRoomService 5/4). I did not read .agents/state.md, .agents/token-log.md,
.agents/review/, any docs/*-Plan.md or docs/history/*.

VERDICT
The code change itself is sound: I found no room that gets a wrong mail tip written or cleared by it, no path that
says a tip was set when none was, and no difference between the two sides or between preview and apply that this
range adds. No CRITICAL, HIGH or MEDIUM finding. Four LOW findings: one reader of the two settings that still treats
them as required (the settings page), one case where the new help promises more than the apply does, one gap in the
changed test, and one pre-existing input weakness whose consequence this range widens.

----------------------------------------------------------------------------------------------------------------------
FINDING 1 - The settings page still marks both settings required, and warns that the module is not configured, in
exactly the state the new help tells the administrator to choose
Severity: LOW. Nothing is written wrongly and nothing is blocked; it is an untrue message on the settings page, and it
pushes the administrator toward typing a text into a box he left blank on purpose. The mechanism is older than this
range; the range rewrote the help of these two fields, made blank a supported value, and left the flag.

Evidence (head):
  Modules/ModuleCatalog.cs:585-586
    new("RestrictedMailTip", "Restricted Room MailTip", "Mail tip given to Restricted rooms outside the ADGT site; leave it blank and those rooms get no mail tip."),
    new("ExecMailTip", "Executive Room MailTip", "Mail tip given to Executive rooms; leave it blank and Executive rooms get no mail tip."),
  Neither passes Required: false, and Modules/ModuleConfigField.cs:45 is
    bool Required = true,
  Services/ModuleConfigService.cs:128-131
    return module.ConfigFields
        .Where(f => f.Required)
        .All(f => config.TryGetValue(ModuleCatalog.IsSecretIdField(f) ? SecretIdKey(f.Key) : f.Key, out var val) && !string.IsNullOrWhiteSpace(val));
  Components/Pages/ModuleConfig.razor:416-420
    @if (!ModuleConfigSvc.IsModuleConfigured(module.Id))
    { <div class="alert alert-warning py-2 mb-3"><small>This module has required fields that are not yet configured.</small></div> }
  Components/Pages/ModuleConfig.razor:460
    @if (field.Required) { <span class="text-danger">*</span> }

Trigger: every other Conference Rooms setting filled in; Restricted Room MailTip or Executive Room MailTip left blank
(never saved, or saved blank), as the help says to do for no mail tip.
Predicted failure: the field carries a red asterisk beside help that says "leave it blank", and the pane shows "This
module has required fields that are not yet configured." for as long as the box stays blank. IsModuleConfigured has
no other caller, so the effect is the banner and the asterisk only.
Better approach: declare the two fields Required: false (the catalog already does this for optional fields elsewhere),
and pin it in the new help test so the flag and the help cannot part again.

----------------------------------------------------------------------------------------------------------------------
FINDING 2 - "leave it blank and ... rooms get no mail tip" is not what a room is left with when the tip it holds is the
setting's own earlier text
Severity: LOW. The result sentence is truthful and README states the limit; but this is the ordinary reason to blank a
setting that holds text, and in that case the help's promise does not come true: the room keeps the tip.

Evidence (head):
  Services/ConferenceRoomService.cs:5922-5925
    internal bool IsRoomTypeMailTip(string text) =>
        ModuleMailTips().Contains(text)
        || FixedMailTips.Contains(text, StringComparer.Ordinal)
        || SlottedMailTips.Any(template => FitsTemplate(text, template.Head, template.Tail));
  Services/ConferenceRoomService.cs:5964
    return new RoomMailTipChange(IsRoomTypeMailTip(current) ? RoomMailTipAction.Clear : RoomMailTipAction.Leave, current, null, onPremises);
  Services/ConferenceRoomService.cs:2133-2134
    else if (tipPlan is { Action: RoomMailTipAction.Leave })
        tipNote = $"The room's mail tip {SaidTip(tipPlan.Previous)} was left in place: {MailTipNotRecognised}.";
  and the two helps at Modules/ModuleCatalog.cs:585-586 (quoted above).

Trigger: Executive Room MailTip held "Executives only." and Executive rooms were given it. The administrator blanks the
setting, as the help says, and re-applies Executive to those rooms (the same with Restricted Room MailTip).
Predicted failure: with the setting empty its old text is in none of the three lists, so the plan is Leave. Each apply
succeeds with "Configured as Executive. The room's mail tip 'Executives only.' was left in place: it does not match a
mail tip the current room-type settings produce." Every such room keeps its tip until someone clears it by hand in
Exchange. Only a room holding one of the service's own texts, or none, ends with no tip.
Better approach: the text cannot be recognised once the setting is blank, so say it where the administrator reads it:
either word the help as what the apply gives ("leave it blank and the type sets no mail tip"), or add one sentence to
the README paragraph naming this case - a tip set from the setting's earlier text stays and must be cleared by hand -
since "changed since the room was given it" (README 1476-1477) does not obviously cover "blanked".

----------------------------------------------------------------------------------------------------------------------
FINDING 3 - The changed test cannot tell which tip a Restricted room at the named site was given, and no test in the
suite does
Severity: LOW (a gap in a test, no wrong behaviour today). The code is right - see "sound" item 2 - but the case the
range most needs held is unguarded.

Evidence (head): ExchangeAdminWeb.Tests/ConferenceRoomTypeOnPremTests.cs
  1839    [InlineData(RoomType.Restricted, "ADGT")]
  1845    SaveSettings(("RestrictedMailTip", "Restricted: book through the coordinators."), ("ExecMailTip", "Executives only."));
  1849-1850
          var held = ConferenceRoomService.MailTipText(Text(RoomMailbox["MailTip"]));
          Assert.NotNull(held);
  The rest of the test asserts only that a later Standard apply clears whatever was held.

Trigger: a later edit that makes the named site read the generic setting (the two switch arms at
Services/ConferenceRoomService.cs:5874-5875 swapped or merged).
Predicted failure: none of the suite's tests fails. With the setting now holding text in this test, a Restricted room at
ADGT would hold either the site's own text or the setting's; both are non-null and both are recognised and cleared, so
the row passes either way. The only other mention of the site's text in the tests is as a held tip to recognise
(line 1882). The new help test runs Restricted at the default site only, so "blank setting, named site, still gets its
own text" - the other half of the help's "outside the ADGT site" - is not asserted anywhere.
Better approach: in the new help test (or beside it) apply Restricted at "ADGT" with RestrictedMailTip blank and with it
holding text, and assert the Set-Mailbox MailTip is the site's template text both times.

----------------------------------------------------------------------------------------------------------------------
FINDING 4 - A Type CSV row whose Site is the named site in another letter case is a Restricted room "outside" it, and
with the setting empty its site tip is now cleared (pre-existing cause; this range widens one consequence)
Severity: LOW. The cause - Site is free text in the CSV and compared exactly - is not this range's, and such a row
already got the wrong booking policy and a wrong tag. What the range changes is the mail tip: before, with the setting
never saved, the room's site tip was replaced by the generic restricted text; now it is cleared and the room has none.

Evidence (head):
  Services/ConferenceRoomService.cs:3399 and 3409
    var site = csv.GetField("Site")?.Trim();
    Site = string.IsNullOrWhiteSpace(site) ? "none" : site,
  Services/Jobs/ConferenceRoomBulkProcessor.cs:511-517 - the type is read with ignoreCase: true, row.Site is passed as typed.
  Services/ConferenceRoomService.cs:5874-5875
    RoomType.Restricted when site == "ADGT" => AdgtRestrictedMailTip,
    RoomType.Restricted => RestrictedMailTip,

Trigger: Type CSV row "room@x,Restricted,<tz>,adgt,," for a room that holds the site's tip; Restricted Room MailTip empty.
Predicted failure: the row succeeds: tag "RoomType:adgt-Restricted", the non-site booking policy, and "The room's mail tip
'This is a restricted room. Email ... if you need assistance with booking this room.', one a room type sets, was
cleared." The preview's MailTip column does say "Cleared: ..." beforehand.
Better approach: outside this range's scope - refuse a Site the module does not know, or match it without regard to
case, in the CSV parse.

----------------------------------------------------------------------------------------------------------------------
CHECKED AND FOUND SOUND

1. The two settings are read with no fallback, and empty takes the existing path. ConferenceRoomService.cs:61-62 are
   Cfg("RestrictedMailTip") and Cfg("ExecMailTip"); Cfg (36-37) gives "" for a key never saved. GetMailTipForType
   (5868-5884) returns null when MailTipText of the value is null, so never saved, saved "" and saved white space are
   all "a type with no mail tip", the same value Standard yields. No empty tip is ever sent.

2. A Restricted room at the named site. The arm "RoomType.Restricted when site == "ADGT" => AdgtRestrictedMailTip"
   (5874) precedes the generic arm and does not read the setting: its tip is unchanged by this range, whatever
   Restricted Room MailTip holds. The help's "outside the ADGT site" matches.

3. Recognition is unchanged. FixedMailTips (5910) still holds VideoRoomMailTip and ExecTipDefault; SlottedMailTips
   (5912-5913) still holds both restricted templates; ModuleMailTips (5894-5906) simply no longer contains the two
   types' texts while their settings are empty. The old Executive text and the old restricted template with any
   address (and with an empty slot, FitsTemplate 5929-5937) are still a room type's.

4. A tip written by hand. With the setting empty the plan is Leave: nothing is sent for the tip (2097, 2143 need
   mailTip != null or Clear), and the result says it was left in place - 2133-2134 for a room that is not synced,
   2454-2457 on-premises. With the setting holding text the type's tip is set over it and the replacement is named,
   which is the module's standing rule and not changed here.

5. A room holding an old built-in text. Setting holds other text: Replace, named with both texts (2131-2132; on-premises
   2441-2442). Setting empty: Clear - the tag alone, then a Set-Mailbox -MailTip $null of its own (2143-2173), said as
   "..., one a room type sets, was cleared."; on-premises through WriteOnPremMailTipAsync with a null tip (2411-2440).

6. One rule on both sides. A synced room's plan is the same PlanMailTip over the on-premises read (1794-1795), and the
   value written there is the same mailTip (2415). For a type made tip-less by an empty setting the on-premises
   branches behave as for Standard: not reported is NotChecked and Partial (1799-1804), not managed is a done step
   that says a left-over tip is cleared by hand (2381-2393), and the preview's "will be Partial" warning appears only
   for a type that has a tip (3477-3478).

7. Preview against apply. BuildTypePreview takes the tip from the same GetMailTipForType (3435) and the action from
   the same PlanMailTip (3449); for the two types with an empty setting the MailTip column reads None, Cleared, Left
   in place or Not cleared exactly as the apply then acts.

8. Reported, audited and mailed consistently. The ledger's words and the step are chosen by mailTip != null (1867,
   2102): "the room type tag" and TagStage when there is none. old_mailTip and new_mailTip are written only for a
   plan that writes (WithMailTipChange 5675-5683: new is null for a clear, old the text held); mailTipChange only
   beside a planned write, NotChecked or NotManaged (5655-5659). Leave and None record no mail tip values. I found no
   sentence, step, ledger entry or audit field that says a tip was set when the type has none.

9. Other readers of the two settings. The only ones are the two properties, the catalog entries and
   IsModuleConfigured (Finding 1). The apply's preflight reads RequiredGroupConfigKeys (371-376, 1724), which names
   neither. No template has either setting in a slot - the slots hold RestrictedContactEmail and ADGTContactEmail -
   and no comparison assumes a non-empty value: every comparison goes through MailTipText, which is null for empty.

10. The tests. AMailTipSettingsHelp_SaysABlankOneGivesNoMailTip_AsTheApplyDoes (1953-1991) would fail without the
    change: on its never-saved pass the old code sent the built-in text, so Assert.Empty(tips) fails, and the old help
    fails the three text assertions. ATypesOldBuiltInMailTip_IsStillRecognised_... (1995-2010) would fail without it
    too: the old code planned Set (Executive) or Replace (Restricted), so the exact message does not match; and it
    fails if either old text is dropped from the recognition lists. The changed theory (1836-1858) needed its
    SaveSettings line - without it Assert.NotNull(held) fails for Restricted at the default site and for Executive -
    and what it used to cover, recognition of the built-in texts, is still covered by the test at 1880-1897 and the
    new one. It does not bite on this change and does not claim to; its one blind spot is Finding 3. No other test in
    the project applies Executive or default-site Restricted expecting a tip, so I expect none to break - not run.

11. README and the helps. README 1469 names the two types as tip-less while their setting is empty; 1471-1475 lists
    the recognised texts as the code holds them, including the old Executive text and both templates. Both helps are
    one sentence and match the switch. The Type tab's page note (ConferenceRooms.razor:259) is still true. Beyond
    Finding 2 I found nothing in them the code does not do. The module version moved 2.22.17 to 2.22.18; no app-wide
    code changed.

NOTED, NOT COUNTED AGAINST THIS RANGE
- The type's tip is read from the settings more than once in one apply (1784 for what is sent, again inside
  PlanMailTip at 5952 and in ModuleMailTips), and ModuleConfigService.ReadModuleConfig (376-397) answers a failed read
  with an empty config. A single failed read at 1784 used to send the built-in text and now sends none, while the
  plan made from the second read says Set or Replace. Both outcomes are wrong, the shape is older than this range,
  and a lasting failure is refused by the preflight; I could not make it worse than before.
- A Restricted room at the named site with ADGT Contact Email empty is given a tip with an empty slot ("... Email if
  you need ..."). Not one of the two settings, not changed here.
- docs/mockups/q1-tabbed.html:239-240 still shows "built-in default" as the two boxes' placeholder. A mock-up, not
  shipped help.
- Not covered by any test, and sound by reading only: a synced room, and the preview, for Restricted or Executive with
  an empty setting.
