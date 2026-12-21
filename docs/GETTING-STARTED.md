# Overwatch: getting started

Overwatch is an **experimental** Home Assistant add-on (newer Home Assistant versions call add-ons "apps"). It is a camera
watchfloor that opens inside Home Assistant's sidebar. Expect rough edges.

## Before you start

- Home Assistant with the Supervisor (Home Assistant OS or Supervised), on an amd64 machine (Intel or AMD).
- Nothing else. A fresh install opens in a **demo** with invented cameras and a sample siren; it reads nothing from your
  Home Assistant and sends nothing anywhere.

## Install

1. Open **Settings -> Apps** (older versions: **Add-ons**) and press **Install app** (the add-on store).
2. Open the menu (three dots, top right) and choose **Repositories**.
3. Paste `https://github.com/MudXtra/Overwatch` and press **Add**. Close the dialog; reload the page if the store does not list
   the app yet.
4. Open **Overwatch** in the store and press **Install**. The Supervisor pulls `ghcr.io/mudxtra/overwatch:<version>`.
5. On the **Info** tab press **Start** and switch on **Show in sidebar**, then open **Overwatch** in the sidebar.

If the install fails with `unauthorized` or `denied` in the Supervisor log, the image package is still private. The
maintainer makes it public once after the first release (see [RELEASE.md](RELEASE.md)); until then Home Assistant needs a
`ghcr.io` registry login that may read packages.

## What you will see

The demo watchfloor shows four sample cameras, a sample siren and sample incidents. These are the tracked browser-test
baselines: synthetic, no real camera or house data.

![Demo watchfloor](../tests/CameraSecurityDashboard.BrowserTests/Baselines/demo-watchfloor.png)

On a phone the same page folds into a single column:

![Demo watchfloor on a phone](../tests/CameraSecurityDashboard.BrowserTests/Baselines/phone-demo-watchfloor.png)

## Connecting your Home Assistant

Only an administrator can leave the demo: press **Connect my Home Assistant** and confirm. After that Overwatch lists your
real cameras and entities for setup (read-only until you save). Camera and siren commands stay behind their own
confirmations; the `allow_ring_commands` option is off by default and never authorizes sirens.

## Options

The app has a few options on its **Configuration** tab: the display name and matching icon, two reserved numbers, and the
Ring Live View switch and entity fields. The defaults are safe; you do not need to change anything to try the demo.

## Updating and removing

New versions appear on the app's page in the store; update from there (see [RELEASE.md](RELEASE.md)). Uninstalling the app
deletes everything Overwatch stored: it keeps all of it in the app's private data folder.
