# Introduction

This project hosts a server with a front end which can be used to build BTCPay Server plugins and store the binaries on some storage.
You can find our live server on [https://plugin-builder.btcpayserver.org/](https://plugin-builder.btcpayserver.org/), that is updated through
[btcpayserver-plugin-builder-infra](https://github.com/btcpayserver/btcpayserver-plugin-builder-infra) repository.

## Build architecture

[Build isolation](docs/build-isolation.md) explains the web application/broker boundary,
the build lifecycle, gVisor, restricted networking, artifact publication and failure handling.
For local setup, see [local development](PluginBuilder.Tests/README.md).

## Prerequisite

The public application requires PostgreSQL, artifact storage, and the internal
build broker. Docker and the `runsc` runtime belong on the broker's Linux host,
not in the public application container. The [infrastructure README](https://github.com/btcpayserver/btcpayserver-plugin-builder-infra#prerequisites)
covers host preparation, firewall rules, deployment and migration.

## Configuration

The application reads the following environment variables.

* `PB_POSTGRES`: Connection to a postgres database (example: `User ID=postgres;Include Error Detail=true;Host=127.0.0.1;Port=61932;Database=btcpayplugin`)
* `PB_STORAGE_CONNECTION_STRING`: Connection string to azure storage to store build results (example: `BlobEndpoint=http://127.0.0.1:32827/satoshi;AccountName=satoshi;AccountKey=Rxb41pUHRe+ibX5XS311tjXpjvu7mVi2xYJvtmq1j2jlUpN+fY/gkzyBMjqwzgj42geXGdYSbPEcu5i5wjSjPw==`)
* `PB_BUILD_BROKER_URL`: Internal broker URL (for example, `http://build-broker:8080`). The API does not fall back to local Docker if the broker is absent or unavailable.
* `PB_BUILD_BROKER_TOKEN_FILE`: Path to the shared broker authentication token file. Deployments require an absolute path mounted read-only into only the application and broker. The development profile resolves its relative fixture path against the project directory. Do not put a production token value in environment variables or source control.
* `PB_CHEAT_MODE`: If set to `true`, it's considered that the server is running in a development environment and will allow to bypass some security checks (right now only registering admin account).
* `PB_ENABLE_LOCAL_ARTIFACT_DOWNLOAD_PROXY`: If set to `true`, loopback artifact URLs can be proxied through the API download endpoint for local development.
* `PB_VERBOSE`: Set to `true` to retain detailed authentication-handler logs. By default, API 401/403 responses under `/api/v1` produce a single contextual denial log.
* `PB_TURNSTILE_SITEKEY` and `PB_TURNSTILE_SECRET` enable server-side Cloudflare Turnstile verification on the public registration and forgot-password forms when both are set. Leave either key unset to disable Turnstile for both forms.
* `ASPNETCORE_URLS`: The url the web server will be listening (example: `http://127.0.0.1:8080`)
* `XDG_CONFIG_HOME`: Parent of the application's persistent data directory on Linux (example: `/datadir`, resulting in `/datadir/BTCPayServer-PluginBuilder`). Keep deployment mounts, including the private broker-download buffer, aligned with this setting.

### Rate limits

In the admin Settings Editor, `RateLimitPermitLimit` and `RateLimitWindowSeconds` control
the shared public limit (default 30 requests per IP every 60 seconds). It still applies
to registration, the plugin directory, rate-limited public API endpoints, and `/health`.

After upgrading, the following POST requests no longer use those settings. Each row
has its own built-in quota per IP on each application instance. Authenticator and
recovery codes share the second-factor quota.

| POST path | Maximum burst | Refill |
| --- | ---: | --- |
| `/forgotpassword` | 3 | 1 request every 60 seconds |
| `/passwordreset` | 5 | 1 request every 12 seconds |
| `/login` | 5 | 1 request every 12 seconds |
| `/login/2fa` and `/login/recovery-code` | 5 | 1 request every 12 seconds |

If your deployment relies on a stricter limit for these requests, configure it at
the reverse proxy before upgrading.

## API

[Admin events and notifications](docs/admin-events.md) documents the admin polling API,
email/webhook subscriptions, signatures, delivery retries, and local agent cursors.
[Admin agent access](docs/admin-agent-access.md) covers revocable tokens, token activity
audits, user/build inspection, listing review and the local connection helper.

Full interactive API documentation is available at [`/docs`](https://plugin-builder.btcpayserver.org/docs) on the live server.

The OpenAPI specification is available at [`/swagger/v1/swagger.json`](https://plugin-builder.btcpayserver.org/swagger/v1/swagger.json).

Publisher endpoints accept a personal API token or HTTP Basic authentication. Create a token in
**Account → Manage Account → API tokens** (`/account/api-tokens`). Choose one plugin or **All my plugins**,
which includes plugins you own now and in the future. Ownership is checked on every request.
Tokens default to 90 days, with 7-day, 30-day, custom (1–365 days), and no-expiry options.

Save the token when it is shown and put it in your CI secret, for example `PUBLISHER_API_TOKEN`:

```bash
curl --header "Authorization: Bearer $PUBLISHER_API_TOKEN" \
  https://plugin-builder.btcpayserver.org/api/v1/plugins/{pluginSlug}/builds/{buildId}
```

Accounts with two-factor authentication must use a token. Changing the password or enabling/disabling
2FA invalidates existing tokens; simply opening the authenticator setup page does not. Failed-password
lockouts do not interrupt publisher tokens, but an administrative account suspension blocks them.
Tokens can be revoked from the same account page, and cannot access the admin API.

Accounts without 2FA can also use their login email and password:

```bash
curl --user "email:password" https://plugin-builder.btcpayserver.org/api/v1/plugins/{pluginSlug}/builds/{buildId}
```
