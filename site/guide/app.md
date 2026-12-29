---
title: App for iPhone, iPad and Mac
nav_title: iPhone, iPad and Mac app
lede: Solo as an app made for Apple devices, with downloads, widgets, notifications and Apple Pencil.
---

## What the app is

The app connects to a Solo instance that you or your team runs. It shows the same projects, boards, tasks and extensions as Solo in a browser. A change that you make in one shows immediately in the other.

It has some things that a browser does not have:

- Boards, notes and sketches made for touch, for Apple Pencil and for the Mac.
- Design docs that stay on the device, with transfers that continue in the background.
- Reminders for your deadlines, also when the app is closed.
- Widgets on the Home Screen of an iPhone or iPad.
- **Edit in app** for concept art on a Mac.

A small number of tasks still need a browser. See [Use a browser for these](#use-a-browser-for-these).

## What you need

| Device | System |
|---|---|
| iPhone, iPad | iOS 26 or iPadOS 26, or later |
| Mac, with Apple silicon or Intel | macOS 26 or later |

Update the instance before you update the app. The app also connects to an older instance, but it then has only the functions of that instance.

## Install

### On a Mac

The app for Mac comes with Solo 2.0 and later.

1. Open the [releases page](https://github.com/HunterAhlquist/Solo/releases) of the repository.
2. In the newest release, download `Solo-<version>-mac.dmg`.
3. Open the file, and drag **Solo** to **Applications**.

The app does not update itself. To update it, download the newer file and replace the app. Your sign-ins stay.

If you used the earlier Solo app on your Mac, see [Move from the earlier Mac app](#move-from-the-earlier-mac-app).

### On an iPhone or iPad

The app is not in the App Store yet. Until it is, open your instance in Safari. To put it on the Home Screen, select **Share**, then **Add to Home Screen**.

## Connect to an instance

1. Open the app and select **Start**.
2. Select **I have an Instance!**
3. Enter the address of the instance, for example `solo.example.com`, and select **Connect**.
4. Select the sign-in button. The sign-in page of the instance opens.
5. Complete the sign-in.

If you do not have an instance, **Installing Solo Server** opens the instructions to [install one](../admin/install.md).

If the instance is on your local network, the device asks if Solo can find devices there. Select **Allow**. Without this permission, the app cannot connect to the instance.

The app stays signed in until you sign out, or until 30 days pass in which you do not use it. The administrator can change the number of days.

## Find your way

| Page | What it shows |
|---|---|
| **Your Tasks** | The tasks that are assigned to you, in all projects. |
| **Projects** | Your projects, with their boards, roadmaps and design docs. |
| **Inbox** | Your notifications. |
| **Assistant** | A chat that answers questions about your work. It appears only if your instance has it. See [Assistant](assistant.md). |
| **Account** | Your instances, the colour scheme, notifications, devices, and the admin settings. |

An iPhone has these pages as tabs. If your instance has the Assistant, the Assistant takes the place of the **Inbox** tab, and a bell at the top of the page opens the inbox. An iPad and a Mac have a sidebar, and the Assistant is the face in the bar. On an iPad, an open task has the face at its top as well. On a Mac, the content of **Account** is in **Settings**, which <kbd>Cmd</kbd>+<kbd>,</kbd> opens.

## Use more than one instance

The app can keep more than one instance and stays signed in to each.

- **iPhone and iPad.** Go to **Account**. Select an instance to change to it, or select **Add Instance**. To remove an instance, swipe it.
- **Mac.** Select **File**, then **Open Instance**, and select an instance or **Add Instance…**. Each instance can have its own window. If the instance is not open, the app asks if you want a new window or the current one.

When you remove an instance, the app also signs you out of it on that device.

## Work without a connection

When the app can't reach the instance, it shows the design docs that you downloaded. You can read and change them.

1. Open the design doc while the app is connected.
2. Select the cloud button, **Download for Offline**.
3. If the design doc has concept art, select **Download Everything** or **Previews Only**.

Your changes stay on the device. The app sends them when it can reach the instance again. The same button then opens a menu with the number of changes to send, **Sync Now**, and **Remove Download**.

If the instance refuses a change, that menu has **Review Changes…**. There you can send the change again, discard it, or select **Export Recovery Zip…** to keep a copy first.

Boards, tasks and roadmaps need a connection.

## Get notifications

1. Go to **Account**, then **Notifications**. On a Mac, open **Settings**.
2. Select **Allow Notifications**.

- **Deadlines.** The device shows a reminder two weeks and one week before a deadline, at 9:00 in your time zone. The app can be closed.
- **Assignments.** While the app runs, you get a notification immediately. When it does not run, an iPhone or iPad looks for new notifications only when the system permits it. This can take hours.

If you close the app by hand from the app switcher, it does not look for new notifications until you open it again. For a message that you can't miss, use the [email digest](notifications.md#email-digest).

## Add a widget

The app has three widgets for the Home Screen of an iPhone or iPad:

| Widget | What it shows |
|---|---|
| **Assigned** | The number of your tasks that are new or in progress. |
| **Assigned Work** | Your work as a board: new, in progress and done. |
| **Upcoming Due** | Your tasks that are due in the next 7 days. |

Hold the background of the Home Screen, select **Edit**, then **Add Widget**, and find Solo. A widget shows the instance that you have open in the app.

## Draw and add art

- **Sketches.** An Apple Pencil draws thinner or thicker when you press it. A drawing tablet and a Force Touch trackpad do the same. See [Sketches](design-docs-sketches.md).
- **Send a drawing from another app.** Use the share sheet on an iPhone or iPad, or **Open With** on a Mac. See [Send a drawing to Solo](design-docs.md#send-a-drawing-to-solo-from-an-ipad-or-iphone).
- **Edit in app.** On a Mac, open concept art in your drawing app, and Solo uploads each save. See [Edit concept art in its app](design-docs.md#edit-concept-art-in-its-app).

## Extensions in the app

The app has its own screens for the Solo AI, Roadmaps and Design Docs extensions. They appear when your instance has the extension.

For other extensions, the app shows the page of the extension inside the app. An extension that is built from Solo's own components can also add to the app's screens. **About** lists the extensions of the instance.

## Use a browser for these

- The first setup of a new instance.
- The setup of the Assistant's model.
- Design Docs: import or export an Obsidian vault, and add text or shapes to a sketch. The app does not show the text in a sketch. It stays in the sketch, and a browser shows it.
- Changes that a super admin makes in the settings of an extension that has no screens in the app.

## Move from the earlier Mac app

Solo releases before 2.0 had a different app for the Mac, which shows the web client in a window. Releases no longer include it, and it does not change into the new app by itself.

1. If you downloaded a design doc in the earlier app, open the app and make sure that no changes wait to be sent.
2. Quit the earlier app.
3. [Install the new app](#on-a-mac). Both apps have the name **Solo**, so the Finder asks what to do. Select **Replace** to remove the earlier app, or **Keep Both**.
4. Open the new app, and connect to your instances. Your sign-ins and downloads do not move to the new app.
5. To end the session of the earlier app, open **Settings**, go to **Signed-in Devices**, and sign it out.

The earlier app continues to work, but it gets no more updates and does not tell you about the new app. On a Mac with macOS 15 or earlier, keep it, or use Solo in a browser.
