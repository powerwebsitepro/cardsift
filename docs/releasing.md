# Releasing cardsift

Releases are built only by the `Release` GitHub Actions workflow (`.github/workflows/release.yml`).

## Steps

1. Make sure `main` has everything for the release and the `CI` checks on `main` are green.
2. Update `<Version>` in `Directory.Build.props` (for example `0.1.0-beta.3`) in a normal PR, so local builds show the same version.
3. Run the [dry run](#dry-run) with the version tag you're about to create (Actions → Release → Run workflow). A tag can't be taken back (see below), so catch problems first.
4. Create and push a tag that matches the version, with a `v` in front:

   ```powershell
   git checkout main
   git pull
   git tag v0.1.0-beta.3
   git push origin v0.1.0-beta.3
   ```

5. The workflow builds, runs all tests, publishes `cardsift.exe`, checks that `cardsift --version` matches the tag, writes `SHA256SUMS.txt`, creates a signed build attestation, and publishes the GitHub release. Tags with a `-` (such as `-beta.3`) become pre-releases.
6. Edit the release notes on GitHub if needed.

## Tags are permanent

Two repository rulesets protect `v*` tags:

- **release tags: create** — only admins can create them.
- **release tags: no move or delete** — nobody can move or delete one, with no bypass.

So a published version always points at the code it was built from. If the workflow fails, nothing is published: fix the problem in a PR, bump the version (for example `0.1.0-beta.3` → `0.1.0-beta.4`) and tag again. Don't reuse a version number. Moving or deleting a tag means switching off the second ruleset first, which should be rare and deliberate.

## Dry run

A pull request that changes `release.yml`, or Actions → Release → Run workflow, runs every step except the attestation and the release, and keeps the built files as a workflow artifact for 3 days. Use it to test changes to the workflow.

## Version numbers

Semantic versioning: `0.1.0-beta.1`, `0.1.0-beta.2` … `0.1.0` (MVP) → `0.2.0` … → `1.0.0`.
