# Build & Release Runbook

Maintainer-facing. How to produce Deskbridge's distributable artifacts locally, and
how the automated release actually works. (End-user install instructions live in
`deployment-guide.md`.)

## What Deskbridge ships

There is **no MSI**. Deskbridge produces three kinds of artifact:

| Artifact | What it is | Produced by |
| --- | --- | --- |
| `Deskbridge.exe` (portable) | Self-contained single-file exe. Bundles the .NET 10 runtime — runs with no install. ~175 MB. | `dotnet publish` |
| `Deskbridge-<channel>-Setup.exe` | **Velopack** installer. Installs per-user to `%LocalAppData%\Deskbridge`, wires auto-update, creates shortcuts. This is what `deployment-guide.md` tells users to run. ~230 MB. | `vpk pack` |
| `Deskbridge-<version>.msix` | MSIX Store package. | CI `msix` job |

The Velopack `Setup.exe` and its companion `*-full.nupkg` / `RELEASES` files are the
auto-update payload: the app checks GitHub Releases on startup and pulls new versions
from these packages.

## Versioning

- **No `<Version>` is set in any csproj.** The version is injected at build time from the
  git tag: `-p:Version=${TAG#v}` (see `.github/workflows/build.yml`).
- The latest released version is the newest `v*` tag (`v1.2.5` when this was written).
- `CHANGELOG.md` has no entries for v1.0.1 to v1.2.4. Changes since the last release are under
  `[Unreleased]`. When cutting a release, give them a heading of their own such as `## [1.3.0]`: the
  release job puts that section on the download page.
- SemVer2 (required by Velopack). A tag **without** a prerelease suffix (`v1.0.0`) ships to
  the **stable** channel; a tag **with** a suffix (`v1.1.0-beta.1`) ships to **beta** as a
  GitHub pre-release. The channel split is driven purely by the presence of a `-` in the
  version string.

## The automated release (the normal path)

Releases are **tag-triggered, not push-triggered.**

- **Push to `main`** → runs the `build` job only: build, test (everything except the traits
  `Category=UAT` and `Category=Slow`), and upload a `win-x64` exe as a 30-day CI artifact. **No release, no version, no installer.**
- **Push a tag `vX.Y.Z`** → runs `build`, then:
  - `release` job: `vpk download github` (previous release, for deltas) → `vpk pack` →
    `vpk upload github --publish` to GitHub Releases on the matching channel.
  - `msix` job: builds and uploads the `.msix`.

So to cut a real release:

```bash
# 1. make sure main is green and CHANGELOG.md has a section for this version
git checkout main && git pull
git tag v1.3.0            # or v1.3.0-beta.1 for a beta
git push origin v1.3.0
# 2. GitHub Actions builds + publishes the Release automatically
```

Don't make the release on the GitHub website instead: `vpk upload` stops when there already is a
release for the tag.

### Still to do for 1.3.0

Everything is on `main` and the changelog is ready. These could not be tested automatically, so try
them with the exe from the latest `main` build (Actions > Build > Artifacts) before pushing the tag.
Copy `%AppData%\Deskbridge` somewhere first; the exe uses the real connections.

- [ ] Connect to a real server, also one without a trusted certificate.
- [ ] Give a wrong password, then the right one with *Remember this password* ticked, and connect again.
- [ ] Interrupt the network for a moment and see the session come back.
- [ ] Full screen with F11, with a session open, and back.

And with the published installer:

- [ ] Run `Setup.exe` over an installed 1.2.5. The connections are still there. Never uninstall 1.2.5
      first: its uninstaller deletes them.

## Building locally (what you run by hand)

### Portable exe

```bash
dotnet publish src/Deskbridge/Deskbridge.csproj \
  --configuration Release --runtime win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:Version=1.0.0 --output publish
# -> publish/Deskbridge.exe
```

### Velopack installer

```bash
# The same version as the Velopack package in Directory.Packages.props
dotnet tool install -g vpk --version 0.0.1298
vpk pack -u Deskbridge -v 1.0.0 -p publish -e Deskbridge.exe \
  --packTitle "Deskbridge" --channel stable
# -> Releases/Deskbridge-stable-Setup.exe  (+ *-full.nupkg, Portable.zip, RELEASES-stable)
```

Both `publish/` and `Releases/` are gitignored.

### Caveats for local builds

- **Unsigned.** No code-signing certificate is configured, so `vpk pack` warns and leaves
  every file unsigned. Fine for local testing; production releases should sign (SmartScreen
  will otherwise flag the installer). Signing params would be added to the `vpk pack`/CI step.
- **Keep `vpk` and the `Velopack` package on the same version.** The CI reads the version from
  `Directory.Packages.props`, so updating the package updates both. After such an update, try the
  whole path once with a beta release: install the old version, let it find the new one, update.

## Dependency updates

Dependabot opens pull requests every week. `dependabot-automerge.yml` lets patch and minor
updates merge by themselves once the build is green. That needs two settings in the repository,
and does nothing without them:

1. *Settings > General > Allow auto-merge*
2. *Settings > Rules* (or branch protection) for `main`, with the `build` check required

Packages that touch the RDP control, WPF-UI or Velopack are worth trying by hand first.

## Related docs

- `deployment-guide.md` — end-user install/config, data locations, network requirements.
- `.github/workflows/build.yml` — the actual CI definition (source of truth).
- `CHANGELOG.md` — version history.
