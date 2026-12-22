# Project map

Overwatch is one SDK solution, `CameraSecurityDashboard.slnx`. The SDK pin is `global.json`. Package versions are locked in `Directory.Packages.props` and each project's `packages.lock.json`.

## Production

| Project | Responsibility |
| --- | --- |
| `src/CameraSecurityDashboard.Domain` | Camera registry, focus, incidents, alarm and media rules |
| `src/CameraSecurityDashboard.Contracts` | Browser-safe identifiers and JSON contracts |
| `src/CameraSecurityDashboard.Application` | Configuration, alarm coordination, inventory projection |
| `src/CameraSecurityDashboard.Infrastructure` | SQLite, event normalization, snapshot files |
| `src/CameraSecurityDashboard.Server` | Ingress, demo catalog, media, alarm, and setup host |
| `src/CameraSecurityDashboard.Client` | Blazor WebAssembly watchfloor |

## Tests and tools

| Project | Responsibility |
| --- | --- |
| `tests/CameraSecurityDashboard.Domain.Tests` | Domain rules |
| `tests/CameraSecurityDashboard.Application.Tests` | Application and inventory rules |
| `tests/CameraSecurityDashboard.Infrastructure.Tests` | Persistence and normalization |
| `tests/CameraSecurityDashboard.Client.Tests` | bUnit client behavior |
| `tests/CameraSecurityDashboard.Server.IntegrationTests` | Ingress, media, alarm, and inventory host tests |
| `tests/CameraSecurityDashboard.BrowserTests` | Playwright fixture and screenshot baselines |
| `tests/CameraSecurityDashboard.Package.Tests` | Home Assistant package shape and changelog |
| `tests/CameraSecurityDashboard.CompatibilityProbe.Tests` | Probe behavior against synthetic fixtures |
| `tools/CameraSecurityDashboard.CompatibilityProbe` | Read-only probe tool; tests supply synthetic fixtures |

## Commands

From the repository root, with the SDK from `global.json` on `PATH`: Use a dedicated shell with `umask 077`: snapshot ownership tests require private temporary directories and reject group-writable ones.

```bash
umask 077
dotnet restore CameraSecurityDashboard.slnx --locked-mode
dotnet build CameraSecurityDashboard.slnx -c Release --no-restore -warnaserror -m:1
dotnet publish src/CameraSecurityDashboard.Client/CameraSecurityDashboard.Client.csproj -c Release --no-restore -o artifacts/browser-client
dotnet test CameraSecurityDashboard.slnx -c Release --no-build --no-restore -m:1
```

The browser project uses the Release client published above, launches `/usr/bin/google-chrome`, and compares PNGs in `tests/CameraSecurityDashboard.BrowserTests/Baselines`. To run just that project:

```bash
dotnet test tests/CameraSecurityDashboard.BrowserTests/CameraSecurityDashboard.BrowserTests.csproj -c Release --no-build --no-restore
```

`UPDATE_SCREENSHOTS=1` rewrites those baselines. Leave it unset to check them.

The package scripts under `tests/CameraSecurityDashboard.Package.Tests` that build a container need Docker. They test the package locally; the supported way to install is the add-on repository in `README.md`.

## Add-on packaging

| Path | Responsibility |
| --- | --- |
| `repository.yaml` | Home Assistant add-on repository manifest (name, URL, maintainer) |
| `overwatch/` | The one discoverable add-on: `config.yaml` (version, image, stage, Ingress), `CHANGELOG.md`, `translations/` |
| `deploy/home-assistant-app` | Container build inputs: `Dockerfile`, `build.yaml`, `rootfs/`, and `scripts/` (`build-image.sh` is the shared build routine CI and release both run) |
| `.github/workflows` | `ci.yml` (checks, build, tests, local image smoke; nothing is published), `release.yml` (main only), `prune-branches.yml` |
| `docs/RELEASE.md` | Release, retry, update and first-package-visibility steps |

Checks that need no Docker: `deploy/home-assistant-app/scripts/changelog-entry.sh <version> overwatch/CHANGELOG.md` and `deploy/home-assistant-app/scripts/container-acceptance.sh --check-manifest overwatch/config.yaml`. The image smoke is `deploy/home-assistant-app/scripts/build-image.sh overwatch:local` then `deploy/home-assistant-app/scripts/container-acceptance.sh overwatch:local`; it needs Docker and the exact SDK from `global.json`, runs on a throwaway local network and publishes nothing.

## Sample catalog

The shipped legacy catalog is `sample-camera-01` through `sample-camera-08`, in that order. Provider, primary eligibility, and persistent-live flags stay on the same positions. Home Assistant entity ids in that catalog use a `sample_` object id and keep their domain (`camera`, `binary_sensor`, `switch`, `script`).

The built-in demo catalog is `demo-entrance`, `demo-camera-02`, `demo-garden`, and `demo-camera-04`. Its media is generated in-process.
