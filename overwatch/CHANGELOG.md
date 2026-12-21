# Changelog

The current release is 0.1.0, an experimental Home Assistant add-on published from this repository. Entries below
0.1.0 describe earlier development stages of the same app, kept for history; they are not separate releases.

## 0.1.0

Experimental — first public release. Overwatch is not yet a supported product: expect rough edges, and treat its
Home Assistant-facing behavior as subject to change while the add-on carries the experimental stage.

- **What 0.1.0 is.** The Home Assistant add-on packaging for Overwatch: the `overwatch` add-on (amd64), its
  Ingress-only server, and the first published image, `ghcr.io/mudxtra/overwatch:0.1.0`. Merging a version bump to
  main publishes that version's image, tag and GitHub release (see `docs/RELEASE.md`). The historical stage entries
  below describe the same app before public packaging; their wording is unchanged.
- **Install is via this repository.** Add `https://github.com/MudXtra/Overwatch` to Home Assistant's add-on
  repositories and install **Overwatch**. Until the GHCR package is marked public (a one-time step after the first
  release, documented in `docs/RELEASE.md`), the Supervisor needs registry credentials to pull the image.
- **The app still opens in the demo.** A fresh install shows the built-in demo (sample cameras, a sample siren,
  sample incidents) and reads nothing from Home Assistant until an administrator presses **Connect my Home
  Assistant**. The service answers only the Supervisor's Ingress peer, plus its own health check.

## 1.0.0-stage7.2

- **Setup is a demo with no real data.** A fresh install opens in a demo: sample cameras, a sample siren, sample
  incidents in History, and a sample Cameras manager you can add to, edit and activate. Nothing is read from Home
  Assistant and nothing is saved while you look around.
- **You choose when to connect.** The demo's **Connect my Home Assistant** button (administrators, with a confirm) is the
  commit step. Only after it does Overwatch look at your Home Assistant: setup then lists your real cameras and entities.
  Before 7.2 the setup screens already read real Home Assistant data; that now waits for this step.
- **The demo is reachable from Settings.** An installed app shows **Open the demo** in Settings. It is a sandbox of sample
  data that lives in your browser tab: your real cameras, sirens and settings are not read or changed. Its sample
  cameras are cards without generated pictures; the full demo with generated pictures is what a fresh install shows.
- **Clear data is the uninstall.** Uninstalling the app in Home Assistant deletes everything Overwatch stores (it keeps
  all of it in the app's private data folder, and uses no configuration folder), so uninstall is "Clear data". Reinstall
  and it starts at the demo again.
- **Upgrading keeps an installed app live.** A configured install stays live with its options and configuration revision
  unchanged; the demo only appears on a fresh install or when you open it from Settings.

## 1.0.0-stage7.1

- **Cameras can be set up in the app.** Administrators get a **Cameras** manager in Settings: add, edit and remove cameras
  with a guided Add path, validation on each field, a visible revision, Save and Cancel, and a prompt before you lose an
  unsaved draft. Each camera can name a snapshot, a live stream, and motion, person, vehicle and doorbell sources.
- **Discovery is an optional, read-only helper.** An administrator can ask Home Assistant for a list of candidate entities
  (id, name, type and availability only). It never calls a service, never fetches media, and never reads attributes, URLs or
  tokens. If Home Assistant is unreachable it says so and keeps your draft.
- **Monitoring is opt-in.** Nothing changes until an administrator confirms the first save of the camera inventory. Until
  then the app keeps the cameras it already had. Saving is protected against two people editing at once: a stale save is
  refused and your draft is kept until you choose to reload.
- **Changes apply without a restart.** Only a camera whose binding changed loses its running stream and cached picture.
  A saved revision that could not activate yet is shown as saved but not active and takes effect on the next restart.
- **Importing the existing cameras** builds a draft from what you have now. It never activates and never overwrites edits.
- **Doorbell** is a new optional role on a camera.
- Sirens are unchanged and legacy. A camera marked not enabled is hidden from monitoring but its media is still reachable
  through Ingress, so do not treat Enabled as an access control. Motion, person, vehicle and doorbell sources are stored for
  later; events are not delivered live in this release. Same door (Home Assistant Ingress only), no new permission or option.

## 1.0.0-stage7.0

- **A fresh install starts in demo mode.** Sample cameras with locally generated pictures and a sample siren, a banner that
  says it is a demo, and no path to Home Assistant: no camera or siren command can reach anything real.
- **Leaving the demo is a choice.** Administrators leave it with a confirm; the choice is remembered across restarts and
  the app then waits empty for real cameras.
- **An installed app stays live.** Any existing saved configuration, including a first revision, keeps the app live: the
  demo never replaces a configured install.
