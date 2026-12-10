# Releasing cardsift

Releases are built only by the `Release` GitHub Actions workflow (`.github/workflows/release.yml`).

## Steps

1. Make sure `main` has everything for the release and the `CI` checks on `main` are green.
2. Update `<Version>` in `Directory.Build.props` (for example `1.2.3-beta.4`) in a normal PR, with the release notes in `docs/release-notes/v1.2.3-beta.4.md`. That is the only place the version is written by hand: local builds show it, and the release checks the tag against it. The `packages.lock.json` files also name the projects' own version, but restore doesn't check it, so leave them alone. If a local build changes those files (it may also switch `Microsoft.NET.ILLink.Tasks` to an older version when your .NET SDK is older than CI's), don't commit that.
3. Run the [dry run](#dry-run) with the version tag you're about to create (Actions → Release → Run workflow). A tag can't be taken back (see below), so catch problems first.
4. Create and push a tag that matches the version, with a `v` in front:

   ```powershell
   git checkout main
   git pull
   git tag v1.2.3-beta.4
   git push origin v1.2.3-beta.4
   ```

5. The workflow checks that the tag matches `<Version>` in `Directory.Build.props`, builds, runs all tests, publishes `cardsift.exe`, checks that `cardsift --version` matches the tag, writes `SHA256SUMS.txt`, creates a signed build attestation, and publishes the GitHub release. Tags with a `-` (such as `-beta.4`) become pre-releases.

   Once code signing is set up ([signing.md](signing.md)), the workflow stops before publishing and waits for the signing request to be approved on SignPath.io (up to about two hours). Approve it there; the workflow then checks the signature, writes the checksum for the signed exe and publishes. If it isn't approved, nothing is published.
6. Edit the release notes on GitHub if needed.

## Tags are permanent

Two repository rulesets protect `v*` tags:

- **release tags: create** — only admins can create them.
- **release tags: no move or delete** — nobody can move or delete one, with no bypass.

So a published version always points at the code it was built from. If the workflow fails, nothing is published: fix the problem in a PR, bump the version (for example `1.2.3-beta.4` → `1.2.3-beta.5`) and tag again. Don't reuse a version number. Moving or deleting a tag means switching off the second ruleset first, which should be rare and deliberate.

## Dry run

A pull request that changes `release.yml`, or Actions → Release → Run workflow, runs every step except the attestation and the release, and keeps the built files as a workflow artifact for 3 days. A pull request builds the version in `Directory.Build.props`; a manual run needs a tag that matches it. Use it to test changes to the workflow.

## Version numbers

Semantic versioning: `0.1.0-beta.1`, `0.1.0-beta.2` … `0.1.0` (MVP) → `0.2.0` … → `1.0.0`.
