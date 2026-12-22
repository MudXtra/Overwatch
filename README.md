# Overwatch

[![Status: experimental](https://img.shields.io/badge/status-experimental-E8BC4E?style=flat-square&labelColor=0B0E1F)](overwatch/CHANGELOG.md)
[![Home Assistant add-on](https://img.shields.io/badge/Home%20Assistant-add--on-5CC8FF?style=flat-square&labelColor=0B0E1F)](#install)

Status: experimental. Overwatch is not ready for general use; [overwatch/CHANGELOG.md](overwatch/CHANGELOG.md) lists what each version contains.

Overwatch is a camera watchfloor: a Blazor WebAssembly client and an ASP.NET Core service, packaged as a Home Assistant add-on. A fresh data directory starts in a built-in demo with sample cameras and a sample siren. That demo does not read or command Home Assistant; it stays that way until an administrator chooses **Connect my Home Assistant**.

The service answers only the Home Assistant Supervisor's Ingress peer, plus its own health check, so it is not a standalone install.

![Demo watchfloor](tests/CameraSecurityDashboard.BrowserTests/Baselines/demo-watchfloor.png)

<sub>Demo mode: invented cameras and incidents. No real camera, siren, name or address appears; these are the tracked browser-test baselines.</sub>

## Install

Requires Home Assistant with the Supervisor (Home Assistant OS or Supervised) on an amd64 machine. See [docs/GETTING-STARTED.md](docs/GETTING-STARTED.md) for the walk-through.

1. In Home Assistant open **Settings -> Apps** (older versions: **Add-ons**) -> **Install app** (Add-on store), open the menu (three dots) and choose **Repositories**.
2. Add `https://github.com/MudXtra/Overwatch`, then install **Overwatch**. The Supervisor pulls `ghcr.io/mudxtra/overwatch:<version>`.
3. Start it and switch on **Show in sidebar**. A fresh install opens in the demo.

The image is a package on the GitHub Container Registry. A newly created package is private until its owner makes it public; while it is private the install fails with a pull error (`unauthorized` or `denied` in the Supervisor log). How releases are published and updated is in [docs/RELEASE.md](docs/RELEASE.md).

## Build and test

Use the .NET SDK pinned in `global.json` and install Google Chrome at `/usr/bin/google-chrome` for the included browser tests. From the repository root: Use a dedicated shell with `umask 077`: snapshot ownership tests require private temporary directories and reject group-writable ones.

```bash
umask 077
dotnet restore CameraSecurityDashboard.slnx --locked-mode
dotnet build CameraSecurityDashboard.slnx -c Release --no-restore -warnaserror -m:1
dotnet publish src/CameraSecurityDashboard.Client/CameraSecurityDashboard.Client.csproj -c Release --no-restore -o artifacts/browser-client
dotnet test CameraSecurityDashboard.slnx -c Release --no-build --no-restore -m:1
```

## Offline demo

The local browser fixture exercises the demo with synthetic data and does not contact Home Assistant. After publishing the client as shown above, run just the browser tests with:

```bash
dotnet test tests/CameraSecurityDashboard.BrowserTests/CameraSecurityDashboard.BrowserTests.csproj -c Release --no-build --no-restore
```

The fixture compares screenshots to `tests/CameraSecurityDashboard.BrowserTests/Baselines`. Two of the demo baselines:

![Demo watchfloor](tests/CameraSecurityDashboard.BrowserTests/Baselines/demo-watchfloor.png)

![Demo watchfloor on a phone](tests/CameraSecurityDashboard.BrowserTests/Baselines/phone-demo-watchfloor.png)

## Layout

See `PROJECTS.md` for the projects and commands, `docs/RELEASE.md` for releases. AI assistants start at `AGENTS.md`.
