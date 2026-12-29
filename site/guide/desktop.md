---
title: Desktop app
nav_title: Windows and Linux app
lede: The desktop app shows Solo in its own window on Windows and Linux.
---

## What the desktop app is

The desktop app is a window around the Solo web client. It connects to a Solo instance that you select. It has the same pages and the same behaviour as Solo in a browser. It can also open [concept art in your drawing app](design-docs.md#edit-concept-art-in-its-app).

For a Mac, use the [app for iPhone, iPad and Mac](app.md). It is a different app. If you have the earlier Solo app on a Mac, see [Move from the earlier Mac app](app.md#move-from-the-earlier-mac-app).

## Install

1. Open the [releases page](https://github.com/HunterAhlquist/Solo/releases) of the repository.
2. In the newest release, download the installer for your system. If the release has no installer for your system, use the newest release that has one.

| System | File |
|---|---|
| Windows | `Solo-<version>-setup.exe` |
| Linux | `Solo-<version>.AppImage` |

## Add an instance

The first time the app starts, it shows the **Settings** window.

1. Enter the address of the instance, for example `https://solo.example.com`.
2. Select **Add**. The app checks that the address is a Solo instance. If the check fails, the app does not add the instance.
3. Complete the sign-in. See [Sign in](#sign-in).
4. The instance opens in a new window.

To add a different instance later, select **File**, then **Settings…** in the menu. The shortcut is <kbd>Ctrl</kbd>+<kbd>,</kbd>.

The app shows each instance by its display name. An administrator sets the name in the [Admin settings](../admin/admin-settings.md#branding). An instance with no display name shows by its address.

## Open an instance

Each instance has one window at most.

1. Select **File**, then **Open Instance** in the menu.
2. Select an instance. An instance that is open is not available in the list. Use the **Window** menu to go to its window.
3. Select **New Window** or **Current Window**. **Current Window** replaces the instance in the window that you used last.

When the app starts, it opens the instance that you used last. The app closes when you close its last window.

## Remove an instance

1. Select **File**, then **Settings…** in the menu.
2. Select **Remove** next to the instance, and confirm.

The app closes the window of the instance and deletes its sign-in from this computer. The session stays on the instance. To end the session, sign out in the app before you remove the instance, or use [Signed-in devices](#signed-in-devices).

## Sign in

The app signs in on a page of your instance, outside the app. The page uses the theme of the instance. It opens in your default browser. When the sign-in is complete, go back to the app.

The app starts the sign-in when you add an instance. To sign in again later:

1. Select **Authorize in browser** in the window of the instance.
2. Complete the sign-in.
3. The app shows your projects.

On some instances, Google shows its account selection in a second window. On other instances, the page goes directly to Google's sign-in. The administrator of the instance selects this. See [For administrators](#for-administrators).

The app stays signed in to each instance. The session ends after 30 days with no use, unless the administrator set a different period.

## Signed-in devices

You can see each app and browser that has a session for your account, and sign one out.

1. Select your account picture in the app bar.
2. Select **Signed-in devices**.
3. Select **Sign out** next to a device. Or select **Sign out all other devices**.

A device that you sign out must sign in again. On an instance that does not use Google, browsers are not in the list, because they sign in through the identity provider each time.

## Keep the app current

The app looks for a newer version by itself, and asks before it installs one. Select **Update Now** to install it. To look for a version immediately, select **Help**, then **Check for Updates…**.

The desktop app contains its own copy of the Solo client. That copy can be older than the instance.

- An extension page can be missing in the desktop app while it shows in a browser. The extension needs a newer client. Update the desktop app.
- If sign-in fails after an update of the instance, update the desktop app.

## For administrators

The app runs the client from a local address and sends API requests to your instance. Each instance in the app has its own local address. The first is `http://localhost:41321`, and the port number increases by one for each instance that a person adds. The **Settings** window shows the local address below each instance.

- **Google.** No change is necessary. Sign-in runs on the address of your instance, which the identity provider knows. By default, the sign-in page shows Google's button, and Google opens a second window. To go directly to Google's sign-in in one window, use redirect mode. See [Desktop sign-in with Google](../admin/configuration.md#desktop-sign-in-with-google).
- **Other identity providers.** Add `https://<your address>/desktop-auth` as a redirect address of the client. See [App sign-in with other providers](../admin/configuration.md#app-sign-in-with-other-providers).

The session period is the `Auth__SessionDays` setting. See [Configuration](../admin/configuration.md).
