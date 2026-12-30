---
title: Configuration
lede: The settings of the container, the identity provider presets, and what to know about proxies, volumes, updates and backups.
---

## How to set a value

Solo reads its settings from environment variables. Set them in the `environment` section of the Compose file. Restart the container after a change.

A variable name uses two underscores between its parts, for example `Auth__ClientId`.

## Settings

### Required

| Variable | Purpose |
|---|---|
| `ConnectionStrings__Default` | The connection to the PostgreSQL database. |
| `Auth__Authority` | The issuer address of the identity provider. |
| `Auth__ClientId` | The OIDC client ID. |
| `Auth__Provider` | `google`, `microsoft` or `generic`. |
| `Setup__Username` | The user name of the setup account. Solo uses it only in the setup wizard. |
| `Setup__Password` | The password of the setup account. It must have 20 characters or more. |

### Optional

| Variable | Default | Purpose |
|---|---|---|
| `Auth__SessionDays` | `30` | The number of days that a session lasts with no use. This applies to the apps and to browsers that sign in with Google. |
| `Auth__HostedSessionMinutes` | `60` | The number of minutes that a page shown inside the app for iPhone, iPad and Mac stays signed in before the app gives it a new sign-in. |
| `Auth__DesktopRedirect` | `false` | Google only. The apps go directly to Google's sign-in, in one window. See [Desktop sign-in with Google](#desktop-sign-in-with-google). |
| `Database__AutoMigrate` | `true` | Apply database migrations at startup. |
| `Email__Smtp__Password` | None | The SMTP password. When you set it, Solo uses it instead of the password in [Admin settings](admin-settings.md#email). Set `Email__Smtp__Host` with it. |
| `Email__Smtp__Host` | None | The SMTP server that `Email__Smtp__Password` is for. Solo sends that password to this server only. Without it, Solo does not use the password. |
| `Themes__Directory` | `/data/themes` | The directory that Solo scans for theme packages. |
| `Extensions__Directory` | `/data/extensions` | The directory that Solo scans for extension packages. |
| `Files__Directory` | None | The directory for [file storage](#file-storage). Without it, extensions cannot store files. |
| `Files__MaxFileMB` | `500` | The size of the largest file that a person can upload, in MB. |
| `Files__MinimumFreeGB` | `2` | The free space that Solo keeps on the disk, in GB. Solo refuses an upload that would leave less. |
| `Extensions__ApiBaseUrl` | The listen address | The address at which background work of an extension reaches the Solo API. |
| `ForwardedHeaders__KnownProxies` | None | Addresses of proxies on public addresses, with commas between them. |
| `ForwardedHeaders__ForwardLimit` | `1` | The number of proxies in front of Solo. |
| `RateLimiting__Auth__PermitLimit` | `10` | The number of sign-in and setup requests that one address can make in one window. |
| `RateLimiting__Auth__WindowSeconds` | `60` | The length of that window, in seconds. |
| `RateLimiting__Invites__PermitLimit` | `60` | The number of project invitations that one person can send in one window. |
| `RateLimiting__Invites__WindowSeconds` | `3600` | The length of that window, in seconds. |
| `RateLimiting__Api__Burst` | `300` | The number of API requests that one caller can make in a burst. |
| `RateLimiting__Api__TokensPerPeriod` | `100` | The number of API requests that a caller gets back in each period. |
| `RateLimiting__Api__PeriodSeconds` | `10` | The length of that period, in seconds. |

The Solo AI extension adds these settings:

| Variable | Default | Purpose |
|---|---|---|
| `Mcp__ApiBaseUrl` | The listen address | The address at which it reaches the Solo API. |
| `Mcp__Assistant__ApiKey` | None | The API key for the [Assistant](../guide/assistant.md). When you set it, Solo uses it instead of the key in Admin settings. Set `Mcp__Assistant__ApiKeyAddress` with it. |
| `Mcp__Assistant__ApiKeyAddress` | None | The address that the key is for, such as `https://api.anthropic.com`. Solo sends the key to this address only. Without it, Solo does not use the key. |

Set `Extensions__ApiBaseUrl` or `Mcp__ApiBaseUrl` only when the container cannot connect to its own listen address.

## Identity provider

One instance uses one identity provider.

| Provider | `Auth__Authority` | `Auth__Provider` |
|---|---|---|
| Google | `https://accounts.google.com` | `google` |
| Microsoft Entra ID | `https://login.microsoftonline.com/<tenant-id>/v2.0` | `microsoft` |
| A different OIDC issuer | The address of the issuer | `generic` |

Solo identifies a person by the issuer and the subject of the token. A person can sign in only after a project owner invited the email address of the account. The super admin from the setup wizard is the exception.

### Profile pictures

Solo shows the profile picture from the `picture` claim. It reads the claim from the ID token. If the ID token does not have the claim, Solo reads it from the userinfo endpoint of the provider, with the access token of the sign-in. Solo uses the access token one time for this and does not keep it. Solo keeps a copy of a picture that only the access token can read, and serves that copy itself.

Microsoft Entra ID does not put the picture in the ID token. Its picture is on Microsoft Graph, and Graph requires the `User.Read` permission. Solo asks for `User.Read` when it signs in with Microsoft. A new app registration in Entra ID has the delegated Microsoft Graph permission `User.Read` by default. If you removed it, add it again under **API permissions**. If your tenant does not let users consent to apps, grant admin consent for `User.Read`, or the sign-in stops at a consent screen.

Some providers include the `picture` claim only after you configure it. For example, Keycloak needs a mapper for `picture`. A person whose provider has no picture is shown with initials.

### Desktop sign-in with Google

The desktop app and the app for iPhone, iPad and Mac sign in to a Google instance on the page `https://<your address>/desktop-auth`. The desktop app opens this page in the browser. The other app opens it in a sign-in window. The page uses the theme of the instance.

By default, the page shows Google's button, and the button opens the Google account selection in a second window. With redirect mode, the page goes directly to Google's sign-in, in the same window, with no click. Redirect mode applies to the apps only. The web sign-in does not change. To use redirect mode:

1. In the Google Cloud console, open your OAuth client.
2. Add `https://<your address>/desktop-auth` as an authorized redirect URI. Use the exact address: no slash at the end and no query.
3. Set `Auth__DesktopRedirect` to `true`, then restart Solo.

Do step 2 before step 3. If the redirect URI is not registered, Google refuses the desktop sign-in.

Use an `https` address. With an `http` address, Safari shows a warning about a non-secure form when Google returns to the page.

### App sign-in with other providers

The desktop app and the app for iPhone, iPad and Mac sign in to every instance on the page `https://<your address>/desktop-auth`. With Microsoft Entra ID or a different OIDC issuer, the page uses the authorization code flow with PKCE. It goes directly to the provider and does not need a client secret.

1. Open the client of your instance at the provider.
2. Add `https://<your address>/desktop-auth` as a redirect URI. Use the exact address: no slash at the end and no query. For Microsoft Entra ID, add it under the **Single-page application** platform, next to `https://<your address>/authentication/login-callback`.

If the redirect URI is not registered, the provider refuses the app sign-in. The web sign-in does not use this address.

Solo reads the discovery document of the provider when it starts. It allows the browser to connect to the origin of `Auth__Authority` and to the origins of the token, userinfo and key endpoints in the document. For silent renewal of the sign-in, it allows the app to frame the origin of the authorization endpoint, and it allows the app to frame its own page `/authentication/login-callback`, where the renewal returns. No other page of Solo can be framed. Solo allows no other origin of the provider. If Solo cannot read the document, it allows only the origin of `Auth__Authority` and tries again one minute later.

## Reverse proxy

The container serves HTTP on port 8080. Terminate TLS in a reverse proxy or a tunnel, and connect it to the container with `http`.

Solo limits requests for each client address. To learn the client address behind a proxy, Solo reads the `X-Forwarded-For` header. Solo trusts that header only from these senders:

- The loopback address.
- A private or link-local address, such as a container network or a LAN.

This covers a proxy on the same host, a proxy on your LAN, and a tunnel container next to Solo.

- If your proxy connects from a public address, name the address in `ForwardedHeaders__KnownProxies`.
- If two proxies are in front of Solo, set `ForwardedHeaders__ForwardLimit` to `2`.

Solo answers health probes at `/healthz`.

## Volumes

| Volume | Path in the container | Content |
|---|---|---|
| `solo-pgdata` | `/var/lib/postgresql/data` (in the `postgres` service) | The database. |
| `solo-themes` | `/data/themes` | Theme packages that you add. |
| `solo-extensions` | `/data/extensions` | Extension packages that you add. |
| `solo-files` | `/data/files` | The files that extensions store. See [File storage](#file-storage). |

The three built-in themes are part of the image. The themes volume is only for themes that you add.

### Host paths

You can use a host path in place of a named volume:

```yaml
volumes:
  - /mnt/tank/apps/solo/themes:/data/themes
```

The container runs as a user that is not root, with UID `1654`. Make the host directory readable for that user. A named volume needs no such step, because the image makes the directory for that user.

If Solo cannot read the directory, it does not load the packages. Solo then starts with the built-in themes only, and gives the reason in the Admin settings and in the startup log. A `Permission denied` message in the startup log has this cause.

Solo writes to the files directory, so make its user the owner:

```bash
sudo chown 1654:1654 /mnt/tank/apps/solo/files
```

## File storage

An extension can keep large files outside the database. File storage is off until you give it a volume:

1. Mount an empty volume at `/data/files`.
2. Set `Files__Directory` to `/data/files`.
3. Restart Solo.

The Compose file in [Install Solo](install.md) does steps 1 and 2. **File storage** in the [Admin settings](admin-settings.md#file-storage) shows whether it works.

Solo gives each file an ID as its name on the disk. People see the title of a file in Solo. Do not change, rename or add files in this directory.

Solo deletes a file about one week after the last use of it in an extension. The file stays in the `trash` directory for 30 more days.

At the first start, Solo writes the file `.solo-files` in the directory. If this file is not there at a later start, Solo stops file storage and deletes nothing. The usual cause is a volume that is not mounted. Mount the correct volume and restart Solo.

Solo does not encrypt these files. If you need encryption, use the encryption of the disk or the dataset.

## Database

Solo uses one PostgreSQL database. Solo applies its migrations at startup. Each extension that stores data has its own schema in the same database, with the name `ext_<id>`. Solo applies the migrations of each extension after its own.

To apply migrations yourself, set `Database__AutoMigrate` to `false`. Solo then also does not apply the migrations of extensions.

## Update

Pull the new image and start the container again:

```bash
docker compose pull
docker compose up -d
```

The image has these tags:

| Tag | Example | Content |
|---|---|---|
| `latest` | `latest` | The newest server release. |
| Full version | `1.14.1` | One exact release. |
| Major and minor version | `1.14` | The newest patch release of that minor version. |
| Commit | `sha-0a1b2c3` | The build of one commit. |

Themes and extensions in the volumes stay in place across an update.

To check which version runs, read the start of the container log:

```bash
docker compose logs solo | head
```

The first line shows the server version and the commit, for example `Solo server 1.15.4+fb976d5…, extension contract 1.9.0.` Each extension that loads has a line with its ID and version. The address `/api/config/version` also shows the server version.

## Backup

Make a backup of the database, and then of the files volume.

The database holds all projects, the audit log, and the data of each extension. It also holds the key that decrypts the SMTP password: restore the two together.

The files volume holds the files that extensions store. The database has only the records of them. Always copy the database **first**. A file does not change after its upload, and Solo keeps a deleted file for 30 days. Thus a later copy of the files has each file that the database needs.

The themes volume and the extensions volume hold only the packages that you copied there. Keep the original package files and you can copy them again.
