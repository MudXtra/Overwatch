# Releases

How an Overwatch version gets published, and how an installed add-on updates. The publishing rules live in
`.github/workflows/release.yml`; this page explains the flow around them.

## A normal release

1. Open a PR that bumps `version` in `overwatch/config.yaml` (plain `MAJOR.MINOR.PATCH`) and adds the matching
   `## <version>` section to `overwatch/CHANGELOG.md`. The PR template's checklist mirrors exactly that.
2. CI (`.github/workflows/ci.yml`) checks the changelog entry and the manifest shape, builds and tests with the
   pinned .NET SDK, and builds and accepts the image locally. CI itself publishes nothing on a PR.
3. Merging to `main` triggers `.github/workflows/release.yml`, which validates that the commit is on `main` and
   that the version is unreleased, builds the image with the shared routine
   (`deploy/home-assistant-app/scripts/build-image.sh`), and pushes exactly `ghcr.io/mudxtra/overwatch:<version>`
   - no `latest` tag, no attestation index. Only after the push succeeds does it create the tag `v<version>` on
   that commit and the GitHub release `v<version>` whose notes are the changelog section for that version plus the
   generated PR notes.
4. If `v<version>` already exists, a push run skips cleanly ("bump the version to release") - every merge that does
   not bump the version is a no-op, and a released version is never released again.

The experimental stage does not change between releases: every 0.x release is experimental until the manifest's
`stage` says otherwise.

## Re-running a release by hand

Actions -> release -> **Run workflow**, and choose `main`. The workflow refuses any other ref. A by-hand run of a
version whose tag already exists fails instead of skipping, because re-releasing a published version is not
allowed; use it only to retry a release that failed before finishing (the tag exists only once the image push
succeeded, so a failed run can simply be run again). Releases are serialized: one release job runs at a time and
is never cancelled mid-push.

## Updating an installed add-on

Once `main` has the new version and the release job has pushed the image, the Home Assistant add-on store offers
the update on the add-on's page (the Supervisor resolves `ghcr.io/mudxtra/overwatch:<version>` from
`overwatch/config.yaml`). Updating restarts the add-on container; the app's data lives in the Supervisor-managed
`/data` folder and survives. For an experimental add-on, expect that occasional breaking changes come with 0.x
versions; the changelog section names them.

## First package visibility

The first push to GHCR creates the `ghcr.io/mudxtra/overwatch` package, which GitHub creates **private** by
default. A private package lets the release succeed but stops the Supervisor (and anyone else) from pulling the
image without registry credentials. The release workflow detects this: after pushing, it logs out of GHCR and tries
an anonymous `docker manifest inspect`; when that fails it files a notice that the package still needs its
one-time public visibility change (Package settings -> Change visibility -> Public, done once by Ray or another
MudXtra owner). Later releases inherit the setting and the check then reports "Anonymous pull works."

## What releases never do

- Publish from a branch that is not `main` (the workflow refuses).
- Re-release a version whose `v<version>` tag already exists (push runs skip; manual runs fail).
- Push a `latest` tag or an attestation index: exactly one tag, the version, as one plain image manifest.
- Publish CI artifacts or packages from pull requests.
