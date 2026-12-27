# Saker detached update handoff

## Present design (27 December 2026)

This section is current. The sections after it are the November 2026 record and
differ where noted here.

- **Native build.** `PublishAot` replaces the managed single file. The publish
  command is unchanged (`dotnet publish -c Release -r win-x64 --self-contained
  true`) but needs the Visual Studio C++ x64 build tools. Part of the helper runs
  as administrator, and a managed program would load a profiler or startup hook
  named in the user's own environment.
- **Installation as administrator.** The unelevated copy in
  `%LOCALAPPDATA%\Saker\Updates` no longer passes that folder's files to
  `msiexec` or the legacy tool. It asks Windows to elevate the *installed* helper
  (`--install-start`). That copies itself to a new `C:\Program Files\Saker Update
  <transaction>` folder, which only administrators can write, and starts the copy
  (`--install-run`). The copy takes the update into the same folder, checks the
  signature, version, size and SHA-256 there and installs from there. ZIP
  extraction happens there too. `result.json` in that folder reports the outcome;
  Windows removes the folder at the next restart, or the next update does.
- **What this does not cover.** A program already running as the user can still
  ask for elevation itself, or replace the unelevated helper or browser process.
  The helper and MSI have no Authenticode signature, so the Windows prompt shows
  an unknown publisher.
- **Profile copies.** An ordinary update makes no profile copy and removes the
  copies that earlier versions made of that profile. Release to Development, a
  changed profile format and Return to Release still copy it. Caches and site
  icons are not copied, and website data beyond its limits is left out and counted
  in `websiteDataLeftOut` instead of stopping the update.
- **Failure.** If nothing was installed and a restart was asked for, the unchanged
  browser reopens and shows the reason once.
- The request has 14 keys (`schemaVersion` 2) and trust comes from
  `Assets\SakerUpdates.json`; see `ReadRequest` in `Program.cs`.

Owner: packaging/build agent. Implemented and published 12 November 2026. The
parent owns the browser client/UI, protected config and app asset integration;
the services agent owns the HTTPS server/signing publisher. Native R6 is frozen
and is not changed by this helper.

## Actual0.1.1 helper R4 publication

The current source adds the user-approved Saker-folder migration contract:
WinExe output, receipt-based legacy/MSI recognition in the exact
`C:\Program Files\Saker` root and preference for the receipt-authenticated
`Saker.exe` entry. Old exact legacy roots and the compatibility native entry
remain supported. The signature, cache-directory leases, parent wait and bounded
installer/inspection behavior are unchanged. R4 published with exit0 and no
compiler warnings/errors, producing37,617,741B, SHA256
`b8df79ac904c3c4b514197c0bc7aceda213064cd52b5b5d4e1665932cd118771`.
The actual AMD64 single-file managed host has Windows GUI PE subsystem2 and
bundles pinned runtime10.0.14. All six source/archive members hash-verify in
publication-r4-evidence.json. The same existing checker was rerun without
recompilation after proving its four linked inputs unchanged, passing24 protocol
and5 cache assertions. Its coverage does not establish runtime acceptance of
new Program root-routing branches. The R4 artifact was copied/hashed into the
active app's UpdateHelper asset before final IDE capture; it has not performed
an update/install or opened a private profile. The immutable R3 result below
still describes0.1.0.
See [packaging migration](../../docs/saker-packaging.md) for source/build state.

## Actual build and bounded checks

`publish-r3/SakerUpdateHelper.exe` is a self-contained, compressed single-file
**managed** .NET10 win-x64 application, not NativeAOT. It is 37,617,464 bytes:

`bf074b02132a895ff50ab37b4a4aae9ebf76d47d6e25754cdcb05538392ec3e6`

The publish and checks actually ended with exit0, zero compiler warnings/errors
and24 offline protocol assertions plus one owned cache-namespace fixture with
five assertions. RSA3072-PSS fixtures accept a valid exact-byte envelope
and reject tampering, wrong versions/channel/product/architecture, expiry,
foreign artifact paths, oversize artifacts, duplicate JSON and ZIP traversal
names. Fixtures create their own ephemeral RSA key in memory; they use no
network, installed browser, profile, provider or installer. No real update or
relaunch has been exercised. The additional owned fixture proved that cache,
ancestor and extracted-stage directory renames are blocked while held, child
writes are allowed and rename works after disposal. It used a fresh fixture
under `checks/`, not the real updater cache. Earlier r1/r2 binaries, logs and
joins remain retained predecessors.

`source-inputs-r3.json` hashes the four compiler/project inputs and two fixture
inputs; its SHA-256 is
`20bd6efc1a19fdc1e152d6dffd19c0a2b66b1dd5a9e84d32abf93b091e56a0e6`.
The exact six source files are retained in `source-r3.zip`, SHA-256
`2780252bd4c881d3ff581ffa04613048a8bafa097309eea52ce81d9fdb2f2a02`.
`publication-r3.json` is the actual source/artifact/resource receipt, SHA-256
`d807381dcbf375653efbf0c1d093516be7b9fe593f27d7b157783e454fd932aa`.
`publication-r3-evidence.json` binds the exact compiler/check logs, resource
sample, publication, source manifest and archive; its SHA-256 is
`10a526345cb4476a194b751270ef2ac0841e114f7cb3d25009e2c7a34c8c312c`.
Every archived source file was independently hash-checked against the manifest.
The stdout/stderr logs and before-resource receipts are adjacent. The measured
owned directory is about204MB; final disk/RAM floors passed. No IDE build claim
is made for this separate CLI-built helper. The browser itself still requires
the actual Visual Studio build and standard stage.

The bounded publisher invocation was `dotnet publish SakerUpdateHelper.csproj
-c Release -r win-x64 --self-contained true -o publish-r3
-p:UseSharedCompilation=false -p:BuildInParallel=false -m:1 --nologo`, with
BelowNormal priority and two-logical-CPU affinity. The cached .NET10.0.14 runtime
was used. The parent copies the final EXE into the browser payload at
`Assets/UpdateHelper/SakerUpdateHelper.exe`. The standard source capturer now
explicitly excludes only that separately built37MB EXE from source-copy rows;
the native source-copy lane retains its16MiB per-file bound. The helper remains
an ordinary hash/length-bound payload member and part of the installed protected
closure. Its actual compiler inputs and source/artifact join are retained here.
The browser source capture includes the public `Assets/SakerServices.json` and
the exact capturer recipe; the parent separately freezes the helper payload hash
before the actual IDE build. No native cap or signature check is relaxed.

## Closed request contract

Only `--request <absolute request.json>` is accepted. The browser creates a new
GUID32 cache directory at `%LOCALAPPDATA%\Saker\Updates\<transactionId>`, copies
the exact protected helper asset there, downloads the artifact and writes the
signed envelope. All files are plain local paths. The helper and request must
be siblings at `SakerUpdateHelper.exe` and `request.json`.

The request has exactly these10 camelCase keys:

```json
{
  "schemaVersion": 1,
  "parentPid": 1234,
  "parentStartUtcTicks": 638000000000000000,
  "installationRoot": "C:\\Program Files\\WebKit Browser Development x64 <identity-prefix>",
  "installIdentity": "<64 lowercase hex>",
  "profileId": null,
  "mode": "legacy",
  "transactionId": "<32 lowercase hex>",
  "envelopePath": "<cache>\\envelope.json",
  "artifactPath": "<cache>\\update.zip"
}
```

`profileId` is null or a32-lowercase-hex existing named profile. `mode` is exactly
`legacy` or `msi`; the latter requires artifact filename `update.msi`. The target
is derived from the fixed ProgramFiles prefix and identity; an arbitrary target
or command is not accepted. Legacy requires protected receiptV3. MSI requires
receiptV4, the approved UpgradeCode/stable35a5… identity and profile policy from
[MSI documentation](../../docs/saker-packaging.md).

The helper reads trust anchors only from the fixed protected
`<installationRoot>\Assets\SakerServices.json`. It checks the receipt/config/
installed helper/native wrapper's exact Administrators-owned protected ACLs and
refuses linked paths. The cached helper must hash-match the installed asset.
Signed config/envelope field names match the server contract; metadata signatures
are RSA-PSS/SHA256 over the exact decoded UTF-8 payload bytes. Artifact URLs use
the fixed HTTPS origin and hash-addressed MSI/ZIP path, and metadata must be
unexpired with a strictly newer numeric version. The helper performs no network
request itself. The browser downloader owns TLS-SPKI pinning and redirect refusal.

## Cache namespace lifetime

R3 corrects a path-handoff gap: the existing file handles pinned verified bytes,
but Windows Installer and `runas` receive paths and reopen them themselves.
`Paths.DirectoryLease` now holds actual canonical directory handles from the DOS
volume root through LocalAppData/Saker/Updates/the transaction. It adds every
created extraction directory, including tools, stage and nested stage paths.
Each handle is opened with `FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS`
and checked for actual directory type, no reparse attribute and the exact final
handle-resolved local path. The share mode permits read/write child operations
and omits delete sharing, preventing cache directory rename/deletion while held.
See [CreateFile sharing and directory flags](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew).

The lease stays alive through signature/hash validation, parent shutdown wait,
elevated installer handoff/wait, verification, result creation and relaunch
request. Its final disposal also covers exceptions. It never holds the installed
application directory; Windows Installer/native updater must be able to replace
that separate protected tree. Immutable artifact/native-tool file handles remain
held across installer execution as before. File opens also validate actual
non-reparse file type after the handle is obtained, rather than relying solely
on an earlier path attribute check.

## Lifetime and installation

The browser starts the helper normally before completing normal shutdown. If the
parent still exists, PID, UTC start ticks and the exact protected browser image
must match. It waits up to10minutes for normal exit; it never kills the browser.
If the process has already exited, the signed request can continue. Receipt
identity and metadata expiry are checked again afterward. An independent update
that changed the current receipt makes the request stale and stops it.

Before installation, the current protected wrapper performs its read-only full
closure/ACL inspection. Legacy ZIP extraction accepts only `stage/` file entries
and one `tools/WebKitDevelopment.exe`, refuses traversal/duplicate/symlink entries,
limits file/entry counts and cumulative bytes, and caps writes before every write
against each declared entry length. The signed native tool and stage-manifest
hashes must match. The native R6 tool independently verifies the entire stage
and current installation again before its existing transactional in-place update.

The unelevated helper starts only the fixed permitted updater with `runas`:
legacy invokes the signed downloaded R6 `--update-in-place`; MSI invokes the
Windows system `msiexec.exe /i <cache>\update.msi /passive /norestart` with an
owned verbose installer log. Any Windows elevation prompt belongs to the user.
The helper remains unelevated and does not change host security settings. It
retains failed artifacts/evidence and does not delete profiles or cache trees.

After installer success0/3010, the new receipt/stage/tool identities and installed
native tool hash must match the signed release. Another native read-only full
closure/ACL inspection precedes relaunch through the canonical protected wrapper:

```text
--launch-current <identity> [--profile-id <id>]
--reuse-owned-profile --restore-session-on-restart
```

Only the helper's own read-only inspection child may be terminated if its
two-minute timeout expires; the browser and installer are not forcibly stopped.
MSI restart-required3010 is recorded separately. A requested relaunch is not a
claim that the resulting browser UI became ready.

## Finite result

The helper writes a new `result.json` beside the request; an existing result is
preserved. Common fields are `kind:Saker-update-handoff-result`, schemaVersion1,
success, updateStarted, relaunchRequested and recordedUtc. Success adds
installerExitCode, rebootSuggested, profilePreserved and targetVersion. Failure
adds errorType and a bounded generic/local validation message. No raw envelope,
exception stack, account, website or profile contents are logged. MSI owns its
separate installer.log. The browser client decides how to present retained
failure/restart status on the next ordinary launch.

Real update, elevation cancellation, rollback and Windows-on-ARM runtime checks
remain untested. Broader testing is deferred; the signatures/path/version checks
are a focused boundary check, not full browser regression acceptance.

Primary .NET references checked12 November2026:
[single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview),
[RSA.VerifyData](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rsa.verifydata?view=net-10.0)
and [ProcessStartInfo.ArgumentList](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.argumentlist?view=net-10.0).
