# Releasing cardsift

Releases are built only by the `Release` GitHub Actions workflow (`.github/workflows/release.yml`).

## Steps

1. Make sure `main` has everything for the release and the `CI` checks on `main` are green.
2. Update `<Version>` in `Directory.Build.props` (for example `0.1.0-beta.1`) in a normal PR, so local builds show the same version.
3. Create and push a tag that matches the version, with a `v` in front:

   ```powershell
   git checkout main
   git pull
   git tag v0.1.0-beta.1
   git push origin v0.1.0-beta.1
   ```

4. The workflow builds, runs all tests, publishes `cardsift.exe`, checks that `cardsift --version` matches the tag, writes `SHA256SUMS.txt`, creates a signed build attestation, and publishes the GitHub release. Tags with a `-` (such as `-beta.1`) become pre-releases.
5. Edit the release notes on GitHub if needed.

If the workflow fails, nothing is published. Fix the problem, delete the tag (`git push origin :refs/tags/v0.1.0-beta.1` and `git tag -d v0.1.0-beta.1`), and tag again.

## Dry run

A pull request that changes `release.yml`, or Actions → Release → Run workflow, runs every step except the attestation and the release, and keeps the built files as a workflow artifact for 3 days. Use it to test changes to the workflow.

## Version numbers

Semantic versioning: `0.1.0-beta.1`, `0.1.0-beta.2` … `0.1.0` (MVP) → `0.2.0` … → `1.0.0`.
