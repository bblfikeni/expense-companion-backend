# SARS Expense Companion

South African expense tracking PWA. This repository is the .NET solution
root: one gateway API, event-driven workers sharing a Postgres schema, and a
separate TanStack Start client in `web/`. The client uses this project as its backend
through `Services/Companion.Api`.

## Stack

- .NET 10 / C# 14
- PostgreSQL 17
- RabbitMQ 4.0 (EasyNetQ)
- Serilog + self-hosted Seq
- EF Core 10 with Npgsql and ASP.NET Core Identity

## Layout

| Path | Purpose |
| --- | --- |
| `Companion.Core/` | Shared primitives (extensions, enums, DTOs). No dependencies. |
| `Companion.Configuration/` | Shared appsettings loading for all service hosts. |
| `Companion.Events/` | Shared event contracts in `Events/`. No dependencies. |
| `Companion.Messaging/` | Messaging plumbing over Core + Events. |
| `Companion.Data/` | Models, repositories, migrations over Core. |
| `Services/Companion.Api/` | Gateway API — `http://localhost:5101` |
| `Services/Companion.Realtime/` | SignalR host — `http://localhost:5102` |
| `Services/Companion.Extraction/` | Receipt parsing components; worker not registered |
| `Services/Companion.Notification/` | Worker |
| `Services/Companion.Reporting/` | Worker |
| `Services/Companion.Scheduler/` | Worker |
| `Tests/Companion.Api.Tests/` | API, integration and extraction tests |
| `web/` | TanStack Start client (git submodule: `bblfikeni/biz-zen-guard`) |

Services never reference each other. Central package management is enabled in
`Directory.Packages.props`; solution-wide build settings live in
`Directory.Build.props`.

## Prerequisites

- .NET SDK 10
- Docker (for local infrastructure and integration tests)
- `dotnet-ef` tool (for EF Core migration commands)

## Getting started

```bash
cp .env.example .env        # then edit the credentials
docker compose --profile infra up -d # Postgres, RabbitMQ, Seq, Mailpit

# Configure local API secrets in Services/Companion.Api/appsettings.Development.Local.json.
# This file is ignored by git. Generate independent keys with:
openssl rand -base64 48
openssl rand -base64 48
# Use the first value for Auth:Jwt:SigningKey and the second for Auth:Otps:Pepper.
# Update ConnectionStrings:CompanionDb to match your PostgreSQL instance.
# Set RabbitMq:ConnectionString in both ignored API and Notification
# appsettings.Development.Local.json files to the same RabbitMQ connection string.
# For real email delivery, set Resend__ApiKey and Resend__From (a verified sender).

dotnet build SarsCompanion.slnx -c Release
dotnet test
dotnet run --project Services/Companion.Api      # http://localhost:5101/health
dotnet run --project Services/Companion.Realtime # http://localhost:5102/health
DOTNET_ENVIRONMENT=Development dotnet run --project Services/Companion.Notification
```

Local endpoints: Postgres `localhost:5432`, RabbitMQ management
`http://localhost:15672`, Seq `http://localhost:5341`.

The API writes one request tracking event when each request in its HTTP pipeline
finishes. Search Seq for `SourceContext = 'Companion.Api.Middleware.RequestTrackingMiddleware'`
and filter by `CorrelationId`, `RoutePattern`, `StatusCode`, or `Outcome`. Use the
response's `X-Correlation-Id` to look up a request. Records use route templates
and omit raw URLs, query strings, request bodies, and incoming headers.

### Run all services with Docker Compose

Copy `.env.example` to `.env` and fill in the credentials. Set
`COMPANION_API_DB` to the local Npgsql connection string using host `postgres`
and the database credentials from `.env`. Generate independent values for
`COMPANION_JWT_SIGNING_KEY` and `COMPANION_OTP_PEPPER` with
`openssl rand -base64 48`. Set `COMPANION_PUBLIC_ORIGIN` to the site's canonical
HTTPS origin before building the web image.

```bash
git submodule update --init web
docker compose --profile app up -d --build
```

The `app` profile starts Postgres, RabbitMQ, Seq, Mailpit, the API, the web
client, and the extraction, notification, realtime, reporting and scheduler
services. The API applies local database migrations on startup. Open
`http://localhost:3200` for the web client and `http://localhost:8080/health`
for API health. The browser uses `COMPANION_WEB_API_URL`, which defaults to the
published API URL. Set `COMPANION_WEB_ORIGIN` to override the API's default CORS
origin. Rebuild the web image after changing its API URL, Google client ID,
mock-mode flag or canonical origin.

Use `docker compose --profile app up -d --build web` to run just the web
container. Point `COMPANION_WEB_API_URL` to an API the browser can reach.
For Google sign-in, set `COMPANION_GOOGLE_CLIENT_ID` and register the browser
origin as an authorized JavaScript origin in Google Cloud.

Local extraction processing defaults to disabled. Apply the API migrations,
provision the extraction role with `infra/sql/extraction-role.sql`, then set
`COMPANION_EXTRACTION_DB` and `COMPANION_EXTRACTION_ENABLED=true` to enable it.
To verify the bundled English and Afrikaans Tesseract data, run:

```bash
docker compose --profile app run --rm --build --no-deps \
  --entrypoint tesseract extraction --list-langs
```

Local notification email delivery defaults to disabled. To enable Resend
delivery, set `COMPANION_NOTIFICATION_EMAIL_ENABLED=true`,
`COMPANION_RESEND_API_KEY` and `COMPANION_RESEND_FROM`.

The public `/contact` form queues messages for the notification worker. Set
`COMPANION_CONTACT_RECIPIENT` to the support inbox and generate a dedicated
`COMPANION_CONTACT_ENCRYPTION_KEY` with `openssl rand -base64 32`. Put both values
in `.env` for local Compose or `secrets/deployment.env` for shared deployment.
For local `dotnet run`, set the same `Contact:Recipient` and `Contact:EncryptionKey`
in the ignored development settings of both the API and notification worker.
Contact delivery uses the configured email provider or development pickup. The
API returns a reference when the message is queued, and the worker sends it to
the support inbox with the submitter's email as the reply address. Reusing the
same submission ID returns the original reference. Support can look up the
reference in `outbox_messages.event_id` and check `published_at` or `failed_at`.
Shared deployments must apply the outbox event ID migration before starting the
updated API. Drain pending contact messages before rotating the shared key.

When running the notification worker with `DOTNET_ENVIRONMENT=Development`,
Discord settings come from `Services/Companion.Notification/appsettings.Development.json`.
Put the webhook URL and any bot token in the `Discord` section of the ignored
`appsettings.Development.Local.json` beside it. Set `Mode` to `Enabled` there
to post a status update to the development webhook after the email provider
accepts a notification. Discord updates contain the service name, subject and
event ID. The worker validates the webhook URL at startup when Discord is
enabled. It queues reports in memory and sends them independently of email
delivery. When the queue fills, it discards new reports and logs their event
IDs. Pending reports can be lost if the worker stops before the queue drains.
Discord rate limits allow up to three attempts per report.

### Shared infrastructure deployment

Run these commands from the repository root on the deployment host. Install GNU
Make, Docker with the Compose plugin, Python 3, and curl. `DOCKER` can point to
an alternate Docker executable. Use `DOCKER_CONTEXT` to select a named context.
Confirm the Docker context and port availability before deploying. The Makefile
uses the `shared` and `stubs` profiles in `docker-compose.yml` with the project
name `companion-shared`.
To override the project name, choose a unique name beginning with `companion-`.

The ICT Tender Platform Compose configuration derives the network names
`ict-tender-prod_backend-net` and `ict-tender-prod_frontend-net`. Confirm the
actual names on the deployment host. The shared deployment references them as
external networks. Override them with `COMPANION_BACKEND_NETWORK` and
`COMPANION_FRONTEND_NETWORK`. PostgreSQL and RabbitMQ are on the backend network
in the ICT configuration. Supply the actual host, port, TLS options and
credentials in each connection string. The service names used for discovery are
prefixed with `companion-`, such as `companion-api` and `companion-web`.

The infrastructure owner must provide an existing Companion database with the
current Companion migrations, a least-privilege extraction account with the
grants in `infra/sql/extraction-role.sql`, and a dedicated Companion RabbitMQ
vhost with permissions for Companion publishers and consumers. The API checks
migration history at startup in this deployment. Use the same Companion vhost
for all three broker connections. The workers declare and use their application
queues in that vhost when they run. Any public DNS, TLS and proxy routing are
configured separately by the infrastructure owner. Seq and Mailpit are local
development services and are outside the shared deployment.

Put production application credentials in `secrets/secret.json`. Copy
[`infra/secret.example.json`](infra/secret.example.json) to that path on the
deployment host or set `COMPANION_SECRETS_FILE` to its location. Populate it
with production values and keep it out of version control and Docker build
contexts. The shared deployment mounts the file read-only in the API,
Extraction, and Notification containers. Give their non-root runtime users
read access. Each application loads `Shared` and its own section at startup.
Use `make rotate-secrets` to pick up changes without rebuilding. For a rotation
that can be reversed, keep the previous file and credentials valid, and point
`COMPANION_SECRETS_FILE` at a new version of the file. Rollback can then select
the old mount path. Overwriting the same path gives both releases the new contents.

Use `secrets/deployment.env` or `DEPLOY_ENV` for the Compose settings below.
Keep both files under the ignored `secrets/` directory or outside the checkout.
Deployment checks their locations and symlink targets. Development credentials
stay in the ignored local settings files. Local and staging hosts skip the
production file.

| JSON setting | Purpose |
| --- | --- |
| `Api:ConnectionStrings:CompanionDb`, `Extraction:ConnectionStrings:ExtractionDb` | PostgreSQL connection strings using separate API and extraction roles |
| `Api:RabbitMq:ConnectionString`, `Extraction:RabbitMq:ConnectionString`, `Notification:RabbitMq:ConnectionString` | Service-specific broker credentials for the same Companion virtual host |
| `Api:Auth:Jwt:SigningKey`, `Api:Auth:Otps:Pepper` | Independent Base64 secrets, each decoding to at least 32 bytes |
| `Api:Auth:Turnstile:SecretKey`, `Api:Seq:ApiKey`, `Api:Payfast` | Credentials for enabled Turnstile, Seq and Payfast integrations |
| `Shared:Contact` | Contact encryption key and recipient shared by the API and Notification |
| `Notification:Resend`, `Notification:Discord` | Resend API key and verified sender, plus the optional Discord webhook and bot token |

For an existing deployment, move database, broker, signing, contact, Resend
and Discord credentials from `deployment.env` into the matching JSON
sections. Move any settings from the former `deployment-api.json` under
`Api`. Keep your existing production signing and encryption keys during the
move so sessions, pending codes and encrypted data remain usable.

| Settings | Required by | Value |
| --- | --- | --- |
| `COMPANION_RABBITMQ_VHOST` | API, Extraction, Notification | Exact name of the dedicated Companion vhost |
| `COMPANION_SECRETS_FILE` | API, Extraction, Notification, optional | Host path to the production JSON file. Defaults to `secrets/secret.json`. |
| `COMPANION_WEB_ORIGIN` | API | Exact browser-facing HTTPS web origin for CORS |
| `COMPANION_WEB_API_URL` | Web | Browser-facing HTTPS API base URL, baked into the web build |
| `COMPANION_PUBLIC_ORIGIN` | Web SEO | Required canonical HTTPS origin without a path; baked into the web build. Deployment and image builds reject a missing or invalid value. Rebuild when it changes. |
| `INDEXNOW_KEY` | Web, optional | Public verification key served at its matching `.txt` URL |
| `COMPANION_DISCORD_MODE` | Notification, optional | Defaults to `Disabled`. Use `Enabled` after configuring the webhook in `secret.json`. |
| `COMPANION_GOOGLE_CLIENT_ID` | API/Web, optional | Public Google OAuth client ID |
| `COMPANION_API_PORT`, `COMPANION_WEB_PORT`, `COMPANION_REALTIME_PORT` | Respective services, optional | Loopback host ports, default `8080`, `3200`, `5102`. Container ports are `8080`, `3000`, `8080`. |

| Command | Effect |
| --- | --- |
| `make help` | List operations |
| `make provision-rabbitmq RABBITMQ_CONTAINER=<node-container>` | Add the Companion vhost and application accounts on a running node of the existing cluster |
| `make validate-apps DEPLOY_ENV=/dev/null` | Validate the Compose model offline with defaults. Omit the override to validate using your deployment settings. |
| `make preflight-apps` | Build a versioned candidate and check production settings, secret mount access and dependencies while the current release stays running |
| `make deploy-apps` | Build and preflight a candidate, then start those exact images and verify readiness |
| `make deploy-web` | Build and start one service. Substitute `api`, `extraction`, `notification`, `realtime`, `reporting` or `scheduler` as needed. The last three are currently stubs and are individually opt-in. |
| `make rotate-secrets` | Preflight and recreate the three credential-consuming services using their current release images |
| `make rollback-apps` | Restore the prior recorded release of the four apps. Use `make rollback-<service>` to restore one service. |
| `make health-apps` | Check the four default services. Use `make health-api` (or another service name) for a partial deployment. |
| `make clean-apps CONFIRM=companion-shared` | Stop and remove all defined Companion app containers in the project, including opt-in services, with their container logs and writable layers |
| `make clean-web CONFIRM=companion-shared` | Stop and remove only this project's web containers. Use the configured `PROJECT_NAME` as `CONFIRM`. |

For RabbitMQ provisioning, put the vhost name in `secrets/deployment.env`
as `COMPANION_RABBITMQ_VHOST`. In `secrets/secret.json`, fill in
`RabbitMq:ConnectionString` under `Api`, `Extraction`, and `Notification`.
Use the same vhost in each string with an explicit username and password.
To use a single account, use the same username and password in all three.
Run `make provision-rabbitmq RABBITMQ_CONTAINER=<node-container>` on the Docker
context that hosts the existing cluster. The command sends passwords to
`rabbitmqctl` through standard input and grants new accounts permissions only
on the configured vhost. It verifies existing passwords and keeps existing
permission rules. Accounts with broker-level tags or access to other vhosts
require a separate dedicated account.

For public search indexing and proxy/CDN checks see `docs/seo-audit.md`. The web
deployment uses the existing external frontend network; the build-time origin and
runtime key are passed through `docker-compose.yml`. Changing the origin
requires rebuilding, while changing the key requires recreating the service.

Before replacing containers, preflight launches one-off probes from the candidate
images. The API checks for pending migrations without applying them. Extraction
checks its database grants, and each broker client checks connectivity. Have the
database owner apply compatible migrations before running deployment.

After Compose starts the selected containers, deployment checks readiness in
parallel. `DEPLOY_TIMEOUT` defaults to 60 seconds for this phase. A failed
rollout restores the previous containers where a recovery point exists and
returns a nonzero status. The pipeline retains versioned images locally and
records release configuration under `secrets/releases/` on the deployment host.
Keep these images and records available for rollback. On the first managed rollout
of an existing stack, the fallback retains its running images and uses the
supplied deployment settings. Later rollbacks restore the recorded settings.
Database migrations and contents of mounted files are outside image rollback.
API `/health` checks PostgreSQL. Web `/` and Realtime `/health` check HTTP
responses. API, Extraction, and Notification open authenticated RabbitMQ
channels using their own service settings. Extraction also checks its required
PostgreSQL objects and grants through catalog queries. Extraction and Notification
mark readiness after setting up their subscriptions. The health commands read that
marker separately from checking broker connectivity. The probes do not consume
messages or send test emails. Reporting and Scheduler report container running state.
Each health command step has a `CHECK_TIMEOUT` (default 25 seconds), and failures
return a nonzero status. Supply `COMPANION_API_HEALTH_URL`,
`COMPANION_WEB_HEALTH_URL` or `COMPANION_REALTIME_HEALTH_URL` as Make or exported
environment variables to check different HTTP endpoints. Defaults use this
deployment's published loopback ports. Cleanup leaves images, bind-mounted
files, volumes, external networks, and shared data in place. If the deployment
environment file is unavailable, add `DEPLOY_ENV=/dev/null` to the cleanup command.

### Database development and tests

EF Core design-time commands read the connection string from the environment.
Set `ConnectionStrings__CompanionDb` to a connection string for your local
database (do not commit credentials), then run, for example:

```bash
dotnet ef migrations list --project Companion.Data
dotnet ef migrations has-pending-model-changes --project Companion.Data
dotnet ef database update --project Companion.Data
```

The test suite includes PostgreSQL integration tests using Testcontainers, so
Docker must be running when executing the full suite.

To use live authentication in `web/`, set `VITE_COMPANION_API_URL=http://localhost:5101`
in `web/.env.development.local` and restart Vite. `bun run dev:mobile` uses the HTTPS
development proxy. For direct HTTP development, set `Cors__AllowedOrigins` on the API
to the exact web origin. Leave the API URL unset to use the public demo. For Google, set
`VITE_GOOGLE_CLIENT_ID` to the same OAuth web client ID as `Auth__Google__ClientId`
and register the web origin as an authorised JavaScript origin. Registration and
password recovery require the Notification worker to deliver codes. Live sign-in
renews the 15-minute access token using an HTTP-only cookie and restores the
session on reload. Use the same site for the browser and API, such as HTTPS
subdomains of the same domain, or route API calls through a same-origin proxy.
Sign out revokes the browser session. Microsoft and LinkedIn sign-in are disabled
pending verified provider configuration. Live users can select a workspace, save
business and profile settings, enter expenses manually, review and approve OCR
results, attach proof, and export recorded expenses.
Apply the current migrations to the Companion database before starting the shared
deployment. The receipt gallery lists the signed-in user’s uploads in the selected workspace.
Existing sessions keep their expiry. A rotation after the migration links the
renewed cookie to its predecessor for sign-out.

Manual entry requires the VAT amount shown on the document. Enter 0 when there
is no VAT. The browser keeps an unresolved manual submission in IndexedDB for
the signed-in profile and workspace so it can retry the same data after a reload.
Once an OCR expense is approved, repeated submissions of the same details are safe.

When the API sits behind a reverse proxy, configure `ReverseProxy:TrustedProxies`
with the exact IP addresses of the immediate trusted proxies, even when Payfast
is disabled. The immediate proxy must supply the real client IP as the last
`X-Forwarded-For` value so visitors behind it have separate contact submission
limits. With Compose, set `COMPANION_API_TRUSTED_PROXIES` to a comma-separated
list of these addresses in `secrets/deployment.env` or the local `.env` file.
If that setting is empty, the API uses `ReverseProxy:TrustedProxies` from its
configuration, with `Payfast:TrustedProxies` as a legacy fallback.
The shared Compose deployment accepts contact submissions only when the trusted
proxy supplies a distinct client IP. A missing or untrusted forwarded address
returns `503` for the contact endpoint.

### Payfast billing

The API reads the `Payfast` configuration section. Debug loads shared defaults
from `appsettings.Development.json` and private values from the ignored
`appsettings.Development.Local.json`. In the shared production deployment,
put the merchant credentials in `Api:Payfast` in `secrets/secret.json`.
Environment variables such as `Payfast__Enabled` can override individual settings.

- Start with `Enabled=true` and `Sandbox=true` using `MerchantId`, `MerchantKey`
  and `Passphrase` from your Payfast sandbox account.
- Generate `TokenEncryptionKey` with `openssl rand -base64 32` and keep it in the
  API secrets. Companion stores the recurring token encrypted and uses its digest
  to match renewals that omit the checkout reference.
- Set `MonthlyAmountCents` and `AnnualAmountCents` using integer ZAR cents.
- Set `ReturnUrl` and `CancelUrl` to the browser’s HTTPS subscription page and
  `NotifyUrl` to the public HTTPS path `/api/billing/payfast/notify` on the API.
- Set `NotificationNetworks` to Payfast’s current callback CIDRs.
- Set `CheckoutTtlMinutes` to the time Companion permits a hosted checkout to
  resume. It defaults to 30 minutes. A retry within this time uses the original
  price. An expired checkout blocks replacement until it is reconciled.
- Configure `ReconcilerProfileIds` with the Companion public profile IDs of
  trusted billing operators. After Payfast confirms that the original checkout
  is closed and unpaid, an operator can call
  `POST /api/billing/payfast/checkouts/{id}/reconcile` with their bearer token
  and a JSON body containing `providerReference`. Use the provider’s case or
  confirmation reference. Companion records the operator, time and reference.
  A verified cancellation notification also closes the checkout. If a verified
  payment later arrives for an operator-closed checkout, Companion records it
  and blocks further checkout until the related subscription is cancelled in
  Payfast and the cancellation is confirmed.

The API records a paid period after it verifies the notification source,
signature, amount and Payfast’s server confirmation. Repeated notifications for
the same payment do not extend the period twice. Sandbox and live billing records
are separate. The account Settings link opens billing status and checkout. Manage
subscription cancellation in Payfast and keep the notification endpoint enabled.
[Payfast custom integration and callback requirements](https://developers.payfast.co.za/documentation/)

### Workspace entitlements

New accounts start a 14-day trial with Premium features. Premium allows unlimited
expenses, PDF, CSV and DOCX exports, and five workspace members including the
billing owner. Free allows PDF exports and 20 expense captures per workspace
per calendar month in South Africa. Manual entries and receipt drafts share the
allowance. Retrying the same successful create request does not take another slot.

An uncancelled subscription enters `Dunning` at the end of its paid period.
Premium continues for five days while Payfast retries. If no verified renewal
arrives, the account enters `PaymentFailed` and the workspace moves to Free.
A cancelled subscription retains access through the paid period. Verified late
renewals restore Premium. Configure the trial and grace periods with
`Entitlements__TrialDays` and `Entitlements__DunningDays`.

On Free, the first 20 items captured in each month retain their normal edit
permissions. Items above that cutoff remain readable and available in PDF, with
receipt changes and submission blocked until the workspace returns to Premium.
Existing members keep their access after downgrade, and adding new members
requires Premium or an active trial.

The workspace entitlement is available at `GET /api/workspaces/{id}/entitlement`.
Downloads are available at `/api/workspaces/{id}/exports/{pdf|csv|docx}`.
The billing owner can add an existing confirmed profile with
`PUT /api/workspaces/{id}/members/{profileId}` or remove a member with `DELETE`.

`GET /api/images` lists those uploads and requires `images:read`. It returns image
metadata with the expense ID and a `nextBefore` cursor. The default page contains
up to 12 images. Pass `before=<nextBefore>` for the next page. Fetch image bytes
with the same bearer token from `/api/expenses/{expenseId}/images/{public_id}/content`.

For local verification and reset codes, use a loopback RabbitMQ broker with the
dedicated `companion-dev-mail` virtual host. On a local Docker Compose broker, create
the virtual host and grant the local RabbitMQ user access.

```bash
docker compose --profile infra exec rabbitmq rabbitmqctl add_vhost companion-dev-mail
docker compose --profile infra exec rabbitmq rabbitmqctl set_permissions -p companion-dev-mail YOUR_RABBITMQ_USER '.*' '.*' '.*'
```

Set `virtualHost=companion-dev-mail` in `RabbitMq:ConnectionString` for the local API
and Notification worker, and restart the API. Use the same virtual host for any
other local workers that share this API's event stream. Run Notification in
Development with a private pickup directory under the Git-ignored `secrets/` folder.

```bash
DOTNET_ENVIRONMENT=Development Channels__Email__PickupDirectory="$PWD/secrets/dev-mail" \
  dotnet run --project Services/Companion.Notification
```

Open the resulting `.eml` file for your test address and copy the code into the
browser. The worker creates a private directory when needed and rejects existing
directories that grant access to other users. Use mode `0700` on Unix, with no
extended ACL on macOS, or restrict the Windows ACL to your account and system
administrators. Delete test mail when
finished. To use Resend, remove the pickup setting, move the API and worker to
their regular virtual host, and configure a verified sender and API key.

## Current implementation and remaining work

- The API supports registration, email verification, password and Google login, password recovery and
  profile updates. Profile endpoints require a bearer token and a matching
  `profilePublicId` query parameter. Password resets revoke existing bearer tokens.
- `POST /api/auth/verify-email` requires `email`, `code`, and `password`.
  The gateway sets the account password only when the email code is verified.
- Google sign-in accepts a Google ID token at `POST /api/auth/google`. Set
  `Auth__Google__ClientId` to the OAuth client ID used by the web client. First-time
  Google sign-up requires `popiaConsent: true` and an address for which Google is
  authoritative (Gmail, or verified Google Workspace with a hosted-domain claim).
  Returning users are identified by the linked Google subject. Email matches never
  automatically link existing password accounts: use password sign-in or recovery
  for those accounts. An authenticated account-linking flow is not implemented.
- Verification and recovery messages are written atomically to the outbox. The
  API's outbox publisher relays committed events through the shared
  `ICompanionMessageBus` implementation in `Companion.Messaging`. The Notification
  worker subscribes through that same EasyNetQ integration to the
  `EmailVerificationRequested` and
  `PasswordResetRequested` event types, then renders HTML and plain-text templates
  from `Services/Companion.Notification/Templates/`. Other services use
  `ICompanionMessageBus.PublishAsync<T>` and `SubscribeAsync<T>` for typed messages;
  both methods use the event type name as their topic. Delivery is at-least-once:
  messages may be published again if the process stops after publishing but before
  marking the outbox row. Publishing always requires persistent messages, broker
  confirmations and mandatory routing. Before a durable subscriber queue exists,
  unroutable messages stay in the outbox for retry.
  Transient failures use exponential backoff (1 second to 5 minutes); after 10
  attempts a row is quarantined with `failed_at`. Unsupported types and invalid
  JSON are quarantined immediately so later messages can proceed. Inspect retained
  rows with `failed_at IS NOT NULL`; after resolving the failure, explicitly replay
  an unexpired event by clearing `failed_at` and `next_attempt_at` and resetting
  `attempts` to zero. Request a fresh code if the original has expired.
  The Notification worker delivers unexpired verification and reset codes through
  Resend. It sends the event ID as an idempotency key and completes only after
  provider acceptance. Persistent delivery failures go to EasyNetQ's error handling.
  Set `Channels__Email__Enabled=false` to disable email consumption explicitly.
  Configure `RabbitMq:ConnectionString` identically for the API and worker, using
  environment variables or their ignored `appsettings.Development.Local.json` files.
  Outbox payloads contain plaintext delivery codes; access control and a retention
  policy are required for deployment.
- Extraction has receipt merging and field parsers for vendor, date, total, VAT,
  VAT number and tax-invoice wording. `FieldParser` composes them and returns
  per-field OCR confidence values. Confidence matching is text-based, so repeated
  tokens elsewhere in a receipt can affect a field's score.
- The extraction schema includes a unique `(expense_id, image_set_hash)` index,
  VAT number and six per-field confidence columns. The extraction host has no
  registered worker or receipt subscription; parsing is not an active pipeline.
  Reporting and Scheduler workers currently idle.
- Realtime has no SignalR hubs.
- Local Seq stores API request records on the `seq-data` Docker volume.
- Worker schema verification exists in the data library and is not wired into the
  placeholder workers. Wire it before adding jobs that access the database.

## Notes

- [PaddleOCR shadow mode and benchmark](docs/ocr-shadow-benchmark.md) covers the
  optional self-hosted PP-OCRv5 service, the labelled receipt harness and its
  measurements. Tesseract remains the expense review engine.
- The [admin OCR comparison](docs/ocr-admin-benchmark.md) covers the storage
  audit, the synthetic fixture commands and the platform administrator workflow.

- Receipt image metadata and bytes live in separate PostgreSQL tables behind
  `IImageStore`. Uploads are capped at 5 MiB per image. The API expires
  unsubmitted drafts after seven days of inactivity by default. The
  [storage and licence audit](docs/free-tier-gaps.md) documents the retention
  settings, the growth estimate and remaining capability gaps.

- Every service calls `builder.Configuration.AddCompanionAppSettings(builder.Environment)`
  from `Companion.Configuration`. It loads `appsettings.json` and optional
  `appsettings.{EnvironmentName}.json` from the service content root, reusing
  .NET host defaults without adding duplicate providers. Environment variables,
  command-line arguments and existing later overrides retain their precedence.
  Each .NET service includes `appsettings.Development.json`, `appsettings.Staging.json`,
  and `appsettings.Production.json` for shared, non-secret overrides. Development
  also loads the ignored `appsettings.Development.Local.json` after the shared file.
  If another checkout has private values in `appsettings.Development.json`, move
  that file to `appsettings.Development.Local.json` before updating the checkout.
  Files added by the extension reload on change. The API currently validates and
  captures its auth and messaging options at startup, so restart after changing them.
  Debug builds of the API always select Development and load `appsettings.json`
  followed by `appsettings.Development.json` and any local Development overrides.
  Keep local secrets in the ignored `.Local.json` file. The shared deployment
  sets `SECRETS_FILE_PATH` for the API, Extraction and Notification in Production.
  Set `DOTNET_ENVIRONMENT=Development` when
  running workers to load their local Development files. The Realtime launch
  profile selects Development.

- The API applies migrations before startup and `/health` checks PostgreSQL
  connectivity. Realtime currently exposes a static liveness endpoint.
- Native AOT is deferred until a verified spike; no project publishes AOT.
