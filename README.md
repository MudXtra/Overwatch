# Overwatch

Experimental, not ready for general use.

Overwatch is a camera watchfloor: a Blazor WebAssembly client and an ASP.NET Core service. A fresh data directory starts in a built-in demo with sample cameras and a sample siren. That demo does not read or command Home Assistant.

No supported Home Assistant add-on installation or published image is provided yet. Do not install this from a registry, a container image, or another workaround. The service answers only the Home Assistant Supervisor's Ingress peer, plus its own health check, so this tree is not a standalone install.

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

See `PROJECTS.md` for the projects and commands. AI assistants start at `AGENTS.md`.
