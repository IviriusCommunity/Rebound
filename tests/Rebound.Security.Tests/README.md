# IPC security checks

Run on Windows from the repository root:

```powershell
dotnet run --project tests/Rebound.Security.Tests -c Release -p:Platform=x64
dotnet run --project tests/Rebound.Security.Tests -c Debug -p:Platform=x64
```

The console runner uses randomly named real Windows pipes and a child process.
It checks the access levels, absolute executable whitelist, peer PID/token,
oversized requests, continued service after rejection, pre-owned pipe names,
a restricted-token impersonation attempt, and the legacy launch parser. It does not install or modify Rebound.

`Everyone` now means any executable for the host's local user and Windows
session. It does not grant other users or network clients access. The default
`ModWhitelist` rejects all clients until absolute executable paths are added.
These checks apply in Debug and Release. A path whitelist is not a boundary
against other code that can modify or inject into the allowed executable.

The legacy launcher resolves only the supported Windows tools in System32.
It verifies the actual pipe security context (including integrity, groups,
privileges and restrictions) against the retained process token, then duplicates
the connected process's primary token and uses
`CreateProcessWithTokenW`, never the ServiceHost token. This preserves the
client's privilege level and requires the host's `SeImpersonatePrivilege`.
On a non-elevated test run, the runner verifies that a missing privilege fails
closed.

When run as administrator, the same runner also starts separate real peers with
medium and high integrity. The medium peer uses a duplicate of the current user's
Explorer token from the same session; Explorer itself is not changed. Each peer
asks the elevated host to launch a diagnostic child through the production
`ClientProcessLauncher`. Independent JSON reports verify the resulting child's
user, session, administrator membership and mandatory integrity level. The
diagnostic child bypasses only the production target allowlist, which is checked
separately by the parser tests. It cannot accept arbitrary commands.

An elevated run has 61 checks; a non-elevated run has 50. A Windows desktop session
with a medium-integrity Explorer belonging to the same user is required for the
elevated checks. Set `REBOUND_SECURITY_RESULTS` to an output folder to collect the
JSON reports; otherwise they go under the test executable's `results` directory.
All test peers exit automatically. No account, UAC policy, service or installation
is changed.

To run the complete non-elevated regression suite while the calling terminal is
elevated, use:

```powershell
dotnet run --project tests/Rebound.Security.Tests -c Release -p:Platform=x64 -- --standard-suite "artifacts/security-tests/standard-run"
```

Use a fresh output directory for each run. This creates a separate medium-integrity
test process and records its actual token plus the 50-check suite log.

Development-registered x64 Release builds were also exercised with the real
ServiceHost and About/Cleanup/Control Panel clients on 2026-12-04. The user made
the UI clicks because remote window capture/activation was unavailable. Actual
process-token inspection confirmed medium integrity for the three clients,
Winver, Disk Cleanup and the Explorer hosting the classic Control Panel. Winver
and Disk Cleanup had the elevated ServiceHost as their parent process.

The real ServiceHost pipe rejected a medium-integrity `msconfig.exe` request with
Win32 error 740 and accepted the same request from an elevated client. The test
closed the resulting msconfig process without changing settings. Reports and
matching IPC binary hashes are under `artifacts/security-tests/packaged-verification`.
The four development registrations remain installed for further testing.

The launcher now acknowledges correlated requests with an ID and Win32 result.
About, Cleanup and Control Panel present failures through client-side app
notifications, with an in-app dialog fallback. Error 740 offers an explicit
"Retry as administrator" action that invokes the original allowlisted System32
target through `runas`. The elevated ServiceHost never substitutes its own token.
Retries expire after five minutes, are bounded to 32 entries and can be consumed
only once. Notification activation carries only a request ID; commands are never
accepted from activation arguments or persisted for later execution. After an
app restart, an old retry shows an expired-request message.

The shared `LegacyLaunch.resw` resource map contains all new user-facing strings
in ar-SA, en-US, es-PY, nl-NL, pt-BR, ro-RO, ru-RU, uk-UA and zh-CN. Existing app
strings are outside this change. The tests cover Unicode request roundtrips,
old-client compatibility, malformed replies, out-of-order correlation and
single-use/expired/bounded retries. Packaged resource inclusion was also checked
with MakePRI for the three client packages. The actual updated ServiceHost
acknowledged a medium-integrity request with error 740 and no child process.
Both Debug and Release passed 61 elevated and 50 non-elevated checks.

The user confirmed the notification/retry flow during the Control Panel's
Legacy > System Configuration test. No UAC prompt appeared: the current machine
has `EnableLUA=1`, `ConsentPromptBehaviorAdmin=5`, `PromptOnSecureDesktop=1`,
and its System32 msconfig manifest declares `autoElevate=true`. Prompt display
is controlled by Windows, not guaranteed by `runas`. No UAC policy was changed.
The user subsequently confirmed the manual checklist with UAC temporarily set
to Always notify: cancellation feedback, approved launch, and rejection of a
post-restart notification. These are user-observed desktop results, separate
from the automated token checks. Evidence is under
`artifacts/security-tests/notifications-verification`.

Signed Native AOT distribution packages, cross-user/session rejection and ARM64 execution
still need separate runtime checks; these tests do not create accounts or switch
sessions.
