<!-- SPDX-License-Identifier: EUPL-1.2 -->
# Disabled and skipped tests

Every test that does not run to an assertion is listed here, conditional skips included, so a green run is never
read as "everything was proved". Re-enabling a test, or a run that proves it, removes or updates its line.

| Test | Kind | Reason (message) | Since | Suspected cause |
|---|---|---|---|---|
| `LogsEndpointTests.ASymbolicLink_IsNeitherListedNorDownloaded` | Runtime skip (`Assert.Skip`) when the machine refuses to create a symbolic link | `Symbolic link creation is not permitted here (<exception type>).` | 2026-11-19 | Windows grants symbolic link creation only with Developer Mode or an elevated account; on a machine without either, the test cannot build its fixture and reports itself skipped instead of passing. Proved by the Linux CI job (469 tests, 0 skipped on both targets, run of 0b12636); a Windows CI step runs it by name since 2026-12-06, today together with the temporary-file test of the line below, and fails when either of the two is skipped (passed there on eaf8bb0, run alone then, 1 succeeded, 0 skipped); only a local Windows machine without the link privilege still skips it. |
| `LogRuleStoreContentionTests.ATemporaryFileThatCannotBeDeleted_DoesNotHideTheResult_AndIsLogged` | Runtime skip (`Assert.SkipUnless`) outside Windows | `Only Windows refuses to delete a file that is open without delete sharing.` | 2026-12-22 | Not a failure: the situation cannot be built elsewhere. It returned early before, so Linux reported it passed without testing. It runs on a local Windows machine; the Windows CI job runs it by name and fails when it is skipped. |
