# Test temp cleanup, branch `fix/test-temp-cleanup` at 51cad915 (NOT merged) - Codex review, verbatim

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base 7382b6e9 .. head 51cad915; 2026-12-01; one general pass with a deletion-safety note. Triage: `.agents/review/reviewer-comparison.md`.

---

**Capability proof**

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse 51cad915` printed `51cad915539831dc8d231df871f9e0e5eedb2a52`.

**I would block this range on the production host.** A pre-existing junction can direct the sweep into unrelated data. Even with ordinary directories, a matching name can authorize deletion of someone else’s folder, and a second run can delete files from a first run that is still active.

### 1. CRITICAL — A linked parent directs recursive deletion into its target

`Candidates` calls `Directory.EnumerateFileSystemEntries(suiteRoot)`. The link check comes afterward and inspects `info.Attributes.HasFlag(FileAttributes.ReparsePoint)` on each **child**. If `ExchangeAdminWebTests` is a junction to a production directory, its ordinary children pass that check. Their lexical parent still matches `suiteRoot`, and an old child reaches `Directory.Delete(path, recursive: true)`. The suite can therefore enumerate the target and erase entire writable subtrees. A linked host-temp ancestor has the same problem. [TestTempFolders.cs, lines 41–42, 67–78, 127–142](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFolders.cs:138)

Establish a private cleanup root and verify its directory identity before creating the run or enumerating leftovers. Keep that identity stable through deletion, including against parent replacement. Add a regression test with a linked parent and an independently owned sentinel that must survive.

### 2. HIGH — A matching name is sufficient evidence of ownership

`if (SamePath(parent, Path.Combine(temp, SuiteFolderName))) return true;` accepts every immediate file and directory. The loose-folder branch accepts any nonempty suffix after `ExchangeAdminWebTests_`. The actual loose-folder producer uses `$"ExchangeAdminWebTests_{Guid.NewGuid():N}"`. An old administrator-created `ExchangeAdminWebTests_Backup` next to the suite root is therefore recursively deleted on an ordinary filesystem. At startup, `Directory.CreateDirectory(run)` also accepts an existing directory if the generated run name collides. [TestTempFolders.cs, lines 41–47](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFolders.cs:41) · [MigrationTargetDatabaseSelectorTests.cs, line 13](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MigrationTargetDatabaseSelectorTests.cs:13) · [TestTempRun.cs, lines 46–53](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:46)

The choice of parent magnifies the consequence. `HostTemp = hostTemp` happens before creation or redirect succeeds, and that value alone enables the background sweep. A drive root, UNC share, resolved relative setting, or Windows fallback when temp variables are unset can become the search location. Use an explicitly trusted parent, reserve each run exclusively, and record ownership there. Leave legacy entries of uncertain origin alone. [TestTempRun.cs, lines 46–53 and 78–89](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:78)

### 3. HIGH — A second run can delete a live first run

The sweep excludes only its own `keep` path. For every sibling it uses the later of `info.CreationTimeUtc` and `info.LastWriteTimeUtc`, with `TimeSpan.FromHours(6)` as the cutoff. A paused run can exceed six hours. A running process can also keep writing inside existing descendants without changing the top-level directory timestamp. A second working copy then treats the first run as abandoned. Recursive deletion can remove unlocked files before encountering a locked database, leaving the active run with only part of its working data. [TestTempFolders.cs, lines 20–24 and 63–83](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFolders.cs:63)

Have each run hold a cross-process lease. Require the sweeper to acquire exclusive cleanup ownership **before** touching any child. Exercise two owners in the regression test, with an artificially old but leased first run. The current test passes only the sweeping run’s own path as `keep`. [TestTempFoldersTests.cs, lines 161–168](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFoldersTests.cs:161)

### 4. MEDIUM — A failed environment update can leave a partial redirect or a deleted temp path

Initialization sets `TMP`, then `TEMP`, then probes `Path.GetTempPath()`. If the second assignment or probe throws, the outer `catch` performs no rollback. `RunFolder` is still null, so `Dispose` returns early. In the opposite direction, `PutTheVariablesBack()` catches both restoration calls together. If restoring `TMP` throws, restoration of `TEMP` is skipped and the caller still removes the folder. Later code in that process can inherit or use a temp path that no longer exists. [TestTempRun.cs, lines 55–75, 108–123 and 126–136](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:55)

Track successful assignments, restore each variable independently on every failure path, and retain the folder if either variable may still reference it. Test failures between the assignments and during restoration.

### 5. MEDIUM — Teardown can remove temp storage still used by a child or exit handler

`PutTheVariablesBack();` followed by `TestTempFolders.RemoveRunFolder(hostTemp, run);` restores only the parent’s environment. A child started during the run keeps its inherited `TMP` and `TEMP`. If it outlives fixture disposal, its next temp-file creation can fail. A nested test process can also lose its entire fresh run directory when the outer run removes the parent tree. In discovery-only execution, the `ProcessExit` callback deletes the directory while the process variables still point there. The callback also stays registered after normal disposal and can delete a recreated path a second time. [TestTempRun.cs, lines 60–66 and 122–123](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:60)

Give surviving children independent temp storage or include them in the run’s lease. Make teardown execute once. If the last consumer cannot be established, defer deletion to a later lease-aware sweep.

### 6. MEDIUM — The redirect test fails on the fallback the fixture explicitly supports

The fixture documents a redirect that “does not take … as for a process running as SYSTEM”. In that case it restores the variables, removes the attempted folder, and leaves `RunFolder` null. The new test unconditionally executes `Assert.NotNull(run);`. A host taking the intended fallback gets a failing test even when initialization behaved exactly as documented. [TestTempRun.cs, lines 18–20 and 60–70](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:60) · [TestTempFoldersTests.cs, lines 56–65](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFoldersTests.cs:56)

Test successful redirection and fallback as separate outcomes. On fallback, verify that both original variables were restored and the attempted folder was safely handled. On success, assert the exact parent directory. The current `IsSuiteEntry` assertion also accepts a loose folder directly under host temp.

### 7. MEDIUM — The boundary test can swallow the very assertion intended to detect an unsafe delete

The injected delete callback runs `Assert.True(TestTempFolders.IsSuiteEntry(HostTemp, path), ...)` **before** `Directory.Delete`. `Sweep` catches every exception from that callback. If an unexpected path reaches it, the assertion is swallowed, the path survives, and the removal count stays unchanged. The final assertions can all pass. There is also a concrete missed mutation: removing the nonempty-suffix check leaves the `ExchangeAdminWebTests_` theory case green because the test never creates that directory and `Directory.Exists(full)` is already false. Removing the leaf reparse-point check likewise leaves the new tests without a link case to catch it. [TestTempFoldersTests.cs, lines 89–126](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFoldersTests.cs:89) · [TestTempFolders.cs, lines 44–47 and 70–84](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFolders.cs:70)

Record every attempted path in the callback and assert the exact set **after** `Sweep` returns. Create the bare-prefix directory on disk, and exercise both a linked leaf and a linked parent.

### 8. LOW — The background sweep can continue deleting after fixture disposal

`_sweep.Wait(SweepWait);` discards the Boolean timeout result. If enumeration or deletion takes over two minutes, disposal proceeds and can return while the task is still deleting siblings. Process exit can interrupt a recursive removal partway through. The captured absolute `hostTemp` and `keep` mean that restoring `TMP` does not itself redirect this task into the current run. [TestTempRun.cs, lines 28, 80–94 and 97–105](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:97)

Bound the sweep’s work, stop accepting candidates at the deadline, and join the in-flight deletion before teardown returns.

### 9. LOW — Concurrent cleanup can report a deletion it did not perform

`delete(entry); removed++;` assumes a normal return means this sweep removed the entry. If another sweep removes it after the age check, `DeleteEntry` can fall through to `File.Delete(path)`, which succeeds for an absent file. Both sweeps can count the same removal. Similarly, `if (!Directory.Exists(runFolder)) return true;` can report a folder gone when an inaccessible path prevented the existence check. The fixture currently discards these results, which limits the impact. [TestTempFolders.cs, lines 74–79, 109–115 and 127–132](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempFolders.cs:109)

Distinguish removal, prior absence, and inability to inspect, or narrow the return contract to what the helper can establish.

### 10. LOW — The SQLite tripwire now exempts startup and background code too

`ScannedSources("SharedTempDatabaseTripwireTests.cs", "TestTempRun.cs")` exempts the whole fixture file. Moving `ClearAllPools()` from teardown into the background task would leave this guard green while allowing pools to be cleared during parallel tests. The current call is correctly in `Dispose`. [SharedTempDatabaseTripwireTests.cs, lines 76–89](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/SharedTempDatabaseTripwireTests.cs:76) · [TestTempRun.cs, lines 84–94 and 113–120](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/TestTempRun.cs:113)

Scope the exception to the single teardown invocation and keep scanning the rest of the file.

**Checked and sound.** For ordinary stable paths, the direct-parent check rejects deeper entries and a normalized `..` escape. The sweep preserves recent siblings, skips an enumerated leaf marked as a reparse point, and continues after an individual delete throws. On successful initialization and normal fixture disposal, the process variables are restored before removal. The diff contains four test-project files and no README, in-app help, or application changes. I reviewed the supplied Git objects without running builds, tests, scripts, or mutation checks.
