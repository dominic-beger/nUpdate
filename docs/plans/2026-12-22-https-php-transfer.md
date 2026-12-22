# nUpdate 5.0: publishing over HTTPS with a PHP script

Execution plan for the decisions agreed on 2026-12-22 (decisions 1 to 18). Branch: `db/https-php-transfer`.

nUpdate Administration gets a fourth built-in way to publish: HTTPS requests to a small PHP script that the user uploads
once next to the feed. It is meant for web hosts that offer PHP but no SFTP. nUpdate 3 and 4 never had an HTTP upload,
so there is nothing to migrate.

## 1. Decisions

| # | Decision |
|---|---|
| 1A | Built in: `TransferProtocol.Https`, appended after `Plugin` (the v5 pre-release migrator reads integer enum values). The provider lives in `nUpdate.Administration.Core`, the script is an embedded resource. |
| 2A | "Export server files…" writes `nupdate-transfer.php` (identical for every project) and `nupdate-transfer.config.php` (the SHA-256 of the secret) into a folder the user picks. The user uploads both once by hand. |
| 2.1A | The script sends its protocol version in `X-nUpdate-Transfer-Version` on every response. The Administration refuses a script that is too old ("export it again and replace nupdate-transfer.php") or too new ("update nUpdate Administration"). The script never replaces itself. |
| 3B | `TransferSettings.EndpointUrl` (new, optional, public). Empty means `nupdate-transfer.php` next to the feed, resolved against the update URL like `Statistics.EndpointUrl`. |
| 4A | Bearer secret as in the statistics script: `Authorization: Bearer <secret>` plus `X-nUpdate-Secret`; the server keeps only the SHA-256 hash and compares with `hash_equals`. The client refuses endpoint URLs that are not `https://`. |
| 5A | The secret is `ProjectSecrets.TransferPassword` / `TransferCredentials.Password`. Switching to HTTPS generates a new one (32 random bytes, `SecretGenerator.CreateSecret`), leaving HTTPS clears it; for HTTPS the field is read-only with "Copy" and "Generate new". |
| 6A | The script writes and deletes `nupdate-statistics.php` and `nupdate-statistics.config.php` in its root and deletes `statistics.php`. Every other name with a PHP-like part (`x.php`, `x.php.zip`, `.phtml`, `.phar`, …) is refused for writing. |
| 7B | Below the script's folder only `.zip` and `.json` files (and the 6A names) are written or renamed; anything below the root except the protected files may be deleted. |
| 7.1 | Always: the root is the script's folder; `..`, `.`, empty segments, backslashes, control characters and absolute paths are refused; no segment may start with a dot; `realpath` must stay below the root; the script's own files, its working folder and the root itself are protected. |
| 8A | Chunked uploads. Chunk size = min(server limit, 8 MiB); HTTP 413 halves it down to 256 KiB; up to 3 retries per chunk, resuming at the offset the server reports; size and SHA-256 are checked before the file is moved into place. |
| 9 | Covered by 8A: chunks go to a temp file in the working folder, which `rename()` moves into place after the check. Last writer wins; no locking. |
| 10A | Every `ITransferProvider` operation; the provider passes the shared contract test. Downloads serve `.zip` and `.json` only. |
| 11A | Certificates are validated by the operating system only; no fingerprint trust for HTTPS. |
| 12A | An internal factory creates the HTTPS provider with an `HttpClient` from `ProjectHttpClientFactory` (proxy, HTTP basic authentication, user agent, 60 s timeout). With basic authentication the secret goes only in `X-nUpdate-Secret`. The public `TransferProviderFactory` still creates HTTPS providers from an absolute `EndpointUrl` (proxy from the settings, no basic authentication). |
| 13A | Both PHP scripts require PHP 7.4 (the statistics script also mysqli with mysqlnd). A Docker test lints both with `php:7.4-cli`. The README's "PHP 7.1+" is corrected. |
| 14A | Project file format 7. Format 6 is read as 7 without changes and written as 7 on the next save. |
| 15A | The HTTPS fields sit in the transfer editor: script URL (optional, the derived URL as placeholder), the secret with Copy and Generate new, "Export server files…", and a two-line instruction. |
| 15.0 | The editor gets the update URL and the HTTP authentication from the project or the earlier wizard steps; FTP/SFTP fields are hidden for HTTPS; the test result names the script and PHP versions; validation asks for an `https://` script URL when the update URL is `http://`; the project card, the summary and the credentials dialog know HTTPS; generating a new secret warns first. |
| 15.1A | Readable protocol names everywhere (picker, project card, summary): "SFTP", "HTTPS (PHP script)", "FTPS (explicit TLS)", "FTPS (implicit TLS)", "FTP (unencrypted)", "Plugin". HTTPS is second in the picker. |
| 15.2B | The running step shows the upload percentage ("Uploading the package… 42 %") for every protocol, when publishing, rebuilding and migrating. Cancelling stays out of scope. |
| 16A | Unit tests to the existing gates; Docker: TLS in the PHP container, the transfer contract, small limits to force chunking and 413, raw-request security tests, end-to-end publish, one UI wizard scenario. |
| 17B | README, BUILDING, `website/api.html`, `website/index.html`, `docs/nuget/README.md`, screenshots. At the release the nupdate.net pages "Getting started" (44) and "Comparison" (45), with the text agreed first. |
| 18B | No rc.2: HTTPS + PHP and code signing ship together in 5.0.0. |

## 2. The server script (`nupdate-transfer.php`, protocol version 1)

### 2.1 Files on the server

| File | Content |
|---|---|
| `nupdate-transfer.php` | The script, embedded in Core as `nUpdate.Administration.Core.Resources.nupdate-transfer.php`, never changed per project. |
| `nupdate-transfer.config.php` | `<?php $nupdateTransferSecretHash = '<sha-256 hex>';` rendered by `HttpsTransferScript.RenderConfig`. |
| `.nupdate-transfer/` | Working folder the script creates on demand: `uploads/<id>.part`, plus an `.htaccess` with `Require all denied` (Apache; harmless elsewhere). Unreachable by clients through rule 7.1. |

### 2.2 Requests

Query-string routing (`?operation=…`), not `PATH_INFO`, because shared hosts handle path info inconsistently. Paths are
relative to the root and use `/`; the empty path is the root. Every response carries `X-nUpdate-Transfer-Version: 1`,
`Cache-Control: no-store`, and JSON except for downloads. Errors are `{"error":{"code","message"}}` with 400, 401, 403,
404, 405, 409, 413, 422 or 500, like the statistics script. Every operation needs the secret.

| Operation | Method | Parameters | Result |
|---|---|---|---|
| `info` | GET | – | `{"api":"nupdate-transfer","version":1,"php":"8.3.1","maxChunkSize":N}`; also removes stale uploads (older than 24 h) |
| `exists` | GET | `path` | `{"type":"file"\|"directory"\|null}` |
| `list` | GET | `path`, `recursive` (0/1) | `{"items":[{"name","path","size","modified","type"}]}`; dot-entries are left out, `modified` is Unix seconds, `type` is `file`, `directory` or `other` |
| `mkdir` | POST | `path` | 204; creates missing parents |
| `delete` | POST | `path` | 204; a missing file is fine; a directory is 409 |
| `rmdir` | POST | `path` | 204; recursive, never follows symlinks; a missing directory is fine; the root is 403 |
| `rename` | POST | `path`, `to` | 204; both names must pass the write rules (2.3); PHP names cannot be renamed |
| `download` | GET | `path` | the bytes (`application/octet-stream`); only `.zip` and `.json` |
| `upload-chunk` | POST | `upload` (32 hex), `offset`; raw body | `{"received":N}`; the offset must equal the bytes received so far (else 409 with `received`); a body shorter than `Content-Length` (PHP dropped it over `post_max_size`) is 413 |
| `upload-status` | GET | `upload` | `{"received":N}` (0 when unknown) |
| `upload-finish` | POST | `upload`, `path`, `size`, `sha256` | 204 after checking size and hash and moving the temp file into place (creating parents); 422 and the temp file removed on a mismatch |

`maxChunkSize` is `post_max_size` minus 64 KiB (8 MiB when it is 0 or larger). PHP's `upload_max_filesize` does not
apply to raw bodies. Authentication reads `HTTP_AUTHORIZATION`, then `apache_request_headers()`, then
`HTTP_X_NUPDATE_SECRET`, and accepts a match in either header, so basic authentication can keep `Authorization`.

### 2.3 Path rules

- **Syntax (7.1)**: refuse backslashes, control characters (`\x00`–`\x1f`, `\x7f`), a leading `/`, empty, `.` and `..` segments, and any segment starting with `.`.
- **Containment (7.1)**: the `realpath` of the target, or of its deepest existing ancestor, must be the root or below it.
- **Protected**: `nupdate-transfer.php` and `nupdate-transfer.config.php` in the root (every operation), the working folder (by the dot rule), and the root itself for `rmdir`, `delete` and `rename`.
- **Write names (6A, 7B)**: `upload-finish` and both sides of `rename` accept a file name that ends in `.zip` or `.json` (case-insensitive) and has no dot-separated part from the executable list (`php`, `php3`–`php8`, `phtml`, `pht`, `phps`, `phar`, `cgi`, `pl`, `py`, `shtml`, `asp`, `aspx`, `jsp`). `upload-finish` also accepts exactly `nupdate-statistics.php` and `nupdate-statistics.config.php` in the root.
- **Delete**: any file below the root except the protected ones (this covers `statistics.php` and the legacy folders of nUpdate 3/4).
- **Download**: `.zip` and `.json` only, never the protected files.

### 2.4 Compatibility

PHP 7.4 syntax only: no `match`, no `str_starts_with` and no named arguments. Only core functions are used: `hash_file`,
`hash_equals`, `random_bytes`, `rename`, `realpath`, `fopen('php://input')`, `stream_copy_to_stream`, `json_encode`
and `ini_get`. Both PHP files are linted with `php:7.4-cli` in a Docker test.

## 3. Changes by assembly

### nUpdate.Administration.TransferInterface (public API)

- `TransferProtocol.Https` (last member): "HTTPS requests to nupdate-transfer.php, the PHP script nUpdate Administration exports".
- `TransferSettings.EndpointUrl` (`string?`): "HTTPS only: the absolute URL of nupdate-transfer.php; null means the script next to the feed".
- Two new entries in `website/api.html`, and an updated summary for `TransferSettings.Directory` (not used by HTTPS).

### nUpdate.Administration.Core

**Transfer**
- `Transfer/HttpsTransferScript` (public static): `ScriptFileName`, `ConfigFileName`, `ProtocolVersion = 1`, `Script` (embedded resource), `RenderConfig(secret)`, and `ExportAsync(folder, secret)`, which writes both files.
- `Transfer/HttpsTransferProvider` (public sealed, `ITransferProvider`):
  - constructor `(Uri endpoint, string secret, HttpClient client, bool secretInHeaderOnly, IFileSystem fileSystem)`; refuses a non-https endpoint with a `TransferException`;
  - `ServerInfo` after connect (`HttpsServerInfo(int ScriptVersion, string PhpVersion, long MaxChunkSize)`);
  - status codes map to `TransferException` messages: 401 is a wrong secret; 404 is no script at the URL; a non-JSON answer means PHP did not run the script; version mismatches follow 2.1A;
  - chunking, retries and `IProgress<TransferProgress>` as in 8A.
- `Transfer/HttpsTransferEndpoint.Resolve(UpdateProject)`: the absolute script URL (3B), which must be https.
- `Transfer/IProjectTransferFactory` and `ProjectTransferFactory(ITransferProviderFactory, IProjectHttpClientFactory)`:
  - `Create(UpdateProject, ProjectSecrets)`;
  - HTTPS uses the project's HTTP client (12A), every other protocol uses `ITransferProviderFactory`.
- `TransferProviderFactory`:
  - `SupportedProtocols` gains `Https`;
  - `Create` builds an `HttpsTransferProvider` from an absolute `EndpointUrl`, with an `HttpClient` that has only the settings' proxy;
  - the host check is skipped for HTTPS.

**Services, project file and secrets**
- `PublishService`, `LegacyFeedMigrator`, `ProjectService` and `StatisticsDeployer` take `IProjectTransferFactory` instead of `ITransferProviderFactory`.
- `ProjectService.TestConnectionAsync(UpdateProject, ProjectSecrets)` returns `TransferConnectionInfo?`: the script and PHP versions for HTTPS, null otherwise.
- `UpdateProject.CurrentFormat = 7`; `ProjectStore` accepts 6 as 7.
- `ProjectSecretsProtection.IsComplete` already requires `TransferPassword` for every protocol except SFTP with a key. A test pins this for HTTPS.

**Progress (15.2B)**
- `PipelineProgress` gets `StepPercentage` (`double?`), and `Percentage` includes it.
- `CompensatingPipeline.Add` gets an overload whose step receives an `IProgress<double>` for its own progress.
- `UploadProgress` aggregates the bytes of several files into one percentage. The upload steps of `PublishService` (create, rebuild) and `LegacyFeedMigrator` use it.

**DI**: `AppServices` registers `IProjectTransferFactory`.

### nUpdate.Administration (Avalonia)

**Protocol names and progress**
- `TransferProtocolNames.Display(TransferProtocol)`, used by:
  - the picker, through an item template with a converter;
  - `MainWindowViewModel` (the card);
  - `ProjectViewModel.TransferSummary` ("HTTPS (PHP script) https://…/nupdate-transfer.php", or "SFTP user@host:22/dir").
- `ViewModelBase.RunBusyAsync` appends the step percentage to the busy text.

**Transfer editor**
- `TransferSettingsEditorViewModel`:
  - `Protocols` order is SFTP, HTTPS, FTPS explicit, FTPS implicit, FTP, Plugin;
  - `IsHttps`, `EndpointUrl` and `EndpointPlaceholder`;
  - a context set by the host dialog: `SetContext(Func<string> updateUrl, Func<HttpAuthenticationSettings?> auth, Func<string?> httpPassword)`;
  - the secret rules of 5A, with the commands `CopySecret`, `GenerateSecret` (confirm first) and `ExportServerFiles` (folder picker);
  - `Validate` for HTTPS checks only the script URL (empty or absolute https; an empty one with an http update URL asks for a script URL) and a present secret;
  - `TestConnectionAsync` builds a transient `UpdateProject` from the context and shows "Connection successful (script 1, PHP 8.3.1)."
- `TransferSettingsEditor.axaml`:
  - a new panel shown by `IsHttps` with the script URL, the secret (masked) with Copy and Generate new, Export server files and the instruction;
  - the host, port, user, password, directory and passive fields are hidden for HTTPS.

**Dialogs**
- `NewProjectViewModel` and `ProjectSettingsViewModel` set the editor context from the update URL and authentication fields.
- `CredentialsViewModel`/`CredentialsWindow`: the "Transfer password" label becomes "Transfer secret" for HTTPS.
- `IFilePickerService` gets `PickFolderAsync` if it does not have one yet.

## 4. Tests

### Unit tests

**Core (gate 100/100)**
- `HttpsTransferProviderTests` with `StubHttpMessageHandler`, covering every operation and these cases:
  - both auth header modes, and refusing http;
  - versions too old, too new or missing;
  - 401, 404, non-JSON answers, JSON errors and network errors;
  - chunk sizes: the server limit, the 8 MiB cap, halving on 413 down to the floor, and failing at the floor;
  - retries with resume through `upload-status` and through a 409 `received`;
  - progress reports and the final hash and size;
  - download writing the file.
- Other Core tests:
  - `HttpsTransferScriptTests`: the resource, the config, the export;
  - `HttpsTransferEndpointTests`;
  - `ProjectTransferFactoryTests`;
  - `TransferProviderFactory` with HTTPS;
  - format 6 to 7;
  - `PipelineProgress` and `CompensatingPipeline` sub-progress;
  - `UploadProgress`;
  - the upload steps reporting progress;
  - `TestConnectionAsync` info.

**Administration (gate 90/90)**
- Editor:
  - protocol switching, including the secret rules;
  - validation and the placeholder;
  - export, copy, and generate with its confirmation;
  - the test result text.
- Protocol names in the picker, card, summary and credentials label.
- The busy text with a percentage.

### Integration tests (Docker)

**Container**
- The PHP image gets `mod_ssl` and port 443, with a certificate generated by the fixture and copied in.
- It also gets `post_max_size = 1M`, and `LimitRequestBody 524288` for `/limited/`.
- The provider in the tests accepts exactly that certificate through the internal constructor.

**Tests**
- `HttpsTransferProviderTests`:
  - the contract with `.zip`/`.json` names;
  - a 3 MB upload into `/limited/`, which exercises chunks and 413;
  - a wrong secret;
  - an outdated script (an older version header) through a patched copy.
- `HttpsTransferSecurityTests` with raw `HttpClient` requests:
  - `..`, encoded `..`, backslashes and control characters;
  - dot-names, `x.php`, `x.php.zip` and `.htaccess`;
  - the protected files, `rmdir` of the root, and a symlink out of the root;
  - downloading `nupdate-statistics.config.php`;
  - renaming a PHP file to `.json`;
  - offset mismatches, a hash mismatch, a missing secret and the secret only in `X-nUpdate-Secret`.
- `PhpCompatibilityTests`: `php -l` on both scripts in `php:7.4-cli`.
- End to end: create, publish, rebuild and delete a package over HTTPS, with statistics set up through the script.
- UI scenario: the wizard with HTTPS, export, then copying both files into the volume, test, create, and publish.

**Coverage settings**: the existing `coverage.config` from the Dependabot fix stays.

## 5. Documentation (17B)

**Repository**
- README:
  - features and requirements (PHP 7.4+, mysqlnd for statistics);
  - a new "Publishing over HTTPS (PHP script)" section: export, upload, script URL, a new secret, basic authentication, large packages, which files the script may write;
  - progress in "Migrating to 5.0";
  - fix the stale "Editing the files of an already created package … not available" sentence.
- BUILDING.md: the TLS and limits in the test container, the PHP 7.4 lint.
- `website/api.html`, `website/index.html:125`, `docs/nuget/README.md:5`.
- New screenshots for the windows that show the transfer editor or protocol names.

**nupdate.net**: pages 44 and 45 at the 5.0.0 release, with the text agreed with the user before publishing.

## 6. Phases

| Phase | Content | Verification |
|---|---|---|
| 0 | This plan | – |
| 1 | TransferInterface: `Https`, `EndpointUrl`; api.html | build, api-docs check |
| 2 | Core: script and export, endpoint, provider, factories, services on `IProjectTransferFactory`, format 7, progress | `Tests/Administration/Core`, gate 100/100 |
| 3 | PHP script | Docker tests of phase 5 |
| 4 | Administration: names, editor, dialogs, progress text, credentials | `Tests/Administration/App`, gate 90/90 |
| 5 | Docker: TLS container, contract, security, chunking, PHP 7.4 lint, end to end, UI scenario | `Category=Integration` with `NUPDATE_REQUIRE_DOCKER=1` |
| 6 | README, BUILDING, website, package README, screenshots | `dotnet format --verify-no-changes`, full run |
| 7 | Full CI job locally (Release, gates, api docs), self-review | all gates |

## 7. Risks and notes

- **Body size limits**: a raw body over `post_max_size` still reaches the script through `php://input`; PHP only emits a start-up warning, which breaks the response headers where `display_errors` is on. The client never sends more than the script announces, and the script answers 413 itself for a larger `Content-Length` and for a body that arrives shorter than announced, so the halving also works when the web server lets the request through. (Found in the Docker tests; the first draft assumed that PHP drops the body.)
- **Header stripping**: some hosts strip `Authorization`, which is why `X-nUpdate-Secret` is always accepted. Some security modules (mod_security) block unusual query strings or raw bodies. The error message names the HTTP status and the URL, so the README can explain it.
- **Atomicity**: `rename()` replaces the target atomically only on the same file system, which holds because the working folder is below the root. On Windows hosts PHP's `rename` replaces existing files as well.
- **Breaking change for plugins**: `ITransferProviderFactory` stays unchanged for plugins. Only the internal services switch to `IProjectTransferFactory`.
- **Order of steps**: the Dependabot update (Avalonia 12.2, coverage settings) is merged into master before this branch is rebased and finished.
