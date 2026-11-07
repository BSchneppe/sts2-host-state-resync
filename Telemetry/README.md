# Optional PostHog repair summaries

Configured builds send bounded repair summaries using RitsuLib's `PostHogTelemetryAdapter`
through the PostHog-managed proxy at `https://slay-divergence.schn3pp3.de`.
There is no custom Cloudflare Worker, R2 bucket or hosted ingest service to deploy.

RitsuLib remains optional. Without a compatible RitsuLib, a configured project capture token,
and the player's `resync_diagnostics` consent, this integration sends nothing.
Registration retries at run start if RitsuLib had not loaded during the mod initializer.

## Configure a build

1. In PostHog, finish the managed-proxy DNS/TLS setup for `slay-divergence.schn3pp3.de`.
2. Copy this project's **Project API key / project capture token** from Project settings.
   The capture token is public and will be embedded in the distributed mod. Use only a project
   capture token here; personal and secret API keys must never be included in a mod build.
3. Put the capture token in a local file outside the repository and build:

   ```sh
   dotnet build -c Release -p:PostHogProjectTokenFile=/absolute/path/to/capture-token
   ```

   The host defaults to `https://slay-divergence.schn3pp3.de`. To use a different project host,
   pass `-p:PostHogHost=https://YOUR-POSTHOG-HOST`. Supply an HTTPS host root; the adapter posts
   PostHog-format batches to `/batch/`. A former custom `/v1/ingest` endpoint is not compatible.

   Build automation may instead set the `PostHogProjectToken` MSBuild property or environment
   variable to the public capture token. Keep that setting explicit: ordinary local/CI/release
   builds without a token are telemetry-disabled. No production token is committed here.
   GitHub tag releases read the repository's `POSTHOG_PROJECT_TOKEN` Actions secret and fail
   if it is missing, so published GitHub downloads retain the Workshop build's configuration.
   Configure it with `gh secret set POSTHOG_PROJECT_TOKEN < /absolute/path/to/capture-token`.
4. Install a compatible RitsuLib, launch the game, and grant the desired `resync_diagnostics`
   request in RitsuLib's telemetry consent/settings page. Declining or revoking it disables capture.

The destination is shown by RitsuLib's consent UI. Configured capture tokens are visible in
assembly metadata by design. The mod never prints their value to its own logs.

## What is sent

The integration registers one Diagnostics request, `resync_diagnostics`:

- `resync.repair_attempt`: repair/skip/failure counts, stable field categories and skip reasons,
  checkpoint age, `apply_ms` and `diagnostics_ms`.
- `resync.divergence`: host strike count and diagnostic duration.
- `resync.checksum_matched`: a newer matching checksum for the host incident.
- `resync.disconnected`: the host exhausted its repair strike budget.

RitsuLib adds anonymous install/session identifiers and system/game metadata. The mod adds its
manifest version and local random run/incident/event IDs. Raw peer IDs, field labels, exception
text, snapshots, logs and ZIPs are not added to these events. `$process_person_profile` is false.

This mod does not register the automatic `state_divergence` upload request. RitsuLib can still
write its local diagnostic ZIPs, which players can share manually. It may separately collect
data for other installed mods according to those mods' requests and the player's consent.

Capture is deferred until after the repair and capped at 128 summary events per run, with at
most 16 pending captures and 16 host incidents. The deferred callback remains on the game
thread because RitsuLib's public capture API builds game/Godot metadata there.

Host incident/run IDs are local to an installation; client and host events cannot automatically
be joined across machines. A matching checksum is recorded literally and does not prove permanent
recovery. Healthy sessions are not counted, so this data alone cannot establish a population-wide
desync rate. Full diagnostic state remains necessary for some root-cause investigations.

## Verify

```sh
dotnet run --project tools/TelemetryTests
dotnet run --project tools/ResyncTests
```

The telemetry harness executes the real bridge/lifecycle source against fake RitsuLib/Godot
surfaces. It verifies managed-host/token binding, optional loading, summary-only consent,
revocation, limits and sanitized categories. It makes no network requests.

A configured release still needs a real-game check with RitsuLib absent, denied consent,
allowed consent and revoked consent. Trigger a known test drift in a multiplayer Debug build
and check PostHog Activity for the events above. Compare `apply_ms` and `diagnostics_ms` to
investigate long pauses. No live event is sent by configuring or building the mod alone.

On 2026-11-07, the v0.3.2 configuration passed a live smoke test with RitsuLib 0.6.10 in an
isolated game profile: denied consent queued no event, granting consent allowed a labelled
`resync.telemetry_smoke_test` event to be delivered, and revoking consent blocked further capture.
The managed proxy separately returned HTTP 200 with `status: Ok` for a labelled .NET endpoint
check using the host and capture token extracted from the Release assembly. This verifies
delivery acceptance; visibility in PostHog Activity requires a dashboard check.

Keep a free plan or an appropriate Product Analytics billing limit in PostHog. The upstream
RitsuLib PostHog adapter treats successful HTTP responses as delivery; it does not inspect
PostHog's `quota_limited` response body. Check PostHog ingestion warnings and billing usage when
events are missing. Local RitsuLib ZIP generation may still add synchronous work during a
divergence even though this integration does not upload ZIPs.

## Contract references

- [RitsuLib PostHog adapter](https://github.com/bakaolc/sts2-ritsulib/blob/main/src/Telemetry/Adapters/PostHogTelemetryAdapter.cs)
- [PostHog managed reverse proxy](https://posthog.com/docs/advanced/proxy)
- [PostHog capture API](https://posthog.com/docs/api/capture)

The adapter constructor and public registration/client API were checked against RitsuLib
source tree `772f280964f2efc7c7e2f29fc59844e68616dd57`.
