# Code signing

`cardsift.exe` is signed through [SignPath Foundation](https://signpath.org), which gives open-source projects a free code signing certificate and signs on [SignPath.io](https://about.signpath.io). A signed exe shows a verified publisher and, once enough people have run it, stops the Windows SmartScreen warning.

Status: **set up in the release workflow, but off.** SignPath Foundation turned down the first application (December 2026). The reason wasn't the code: the program is for projects that already have public trust and visibility (stars, forks, contributors, articles or discussions elsewhere), and cardsift was too new. They invited a new application once the project is better known; a paid SignPath subscription would also work with this workflow. Until the steps below are done, releases are published unsigned, as before.

## How it works

1. The `Release` workflow builds and tests `cardsift.exe` as before, then uploads it as a workflow artifact (`cardsift-unsigned`).
2. The `sign` job sends that artifact to SignPath. SignPath checks that GitHub Actions built it on GitHub-hosted runners, then waits for a person to approve the request.
3. An approver opens the request on SignPath.io and approves it. SignPath signs the exe with the SignPath Foundation certificate and adds a timestamp.
4. The `sign` job checks that the signature is valid, from SignPath Foundation and timestamped, and that the signed exe reports the right version, then writes `SHA256SUMS.txt` for the signed file.
5. The `publish` job attests and publishes the signed exe.

If signing fails, is rejected or isn't approved within about two hours, nothing is published. Signing changes the file, so the checksum and the build attestation are for the signed exe.

The `sign` job runs only for a tag push, and only when the repository variable `SIGNPATH_ORGANIZATION_ID` is set. Dry runs never sign.

## One-time setup

1. **Apply** at [signpath.org/apply](https://signpath.org/apply). cardsift meets the [conditions](https://signpath.org/terms): OSI-approved license (Apache-2.0), no proprietary code, actively maintained, already released in the form to be signed (unsigned v0.1.0), and it documents what it does in the README. They also look for public visibility (see Status above), so apply once cardsift has it. When asked, describe it as a tool that finds stored payment card numbers on your own PC (PCI DSS data discovery), not a tool that looks for exploitable vulnerabilities, which the conditions exclude.
2. **Turn on two-factor authentication** for SignPath and GitHub. SignPath requires it for every team member.
3. **In SignPath**, once accepted:
   - Project slug: `cardsift`.
   - Signing policy slug: `release-signing`, with manual approval, approver: the repository owner.
   - Trusted build system: the predefined **GitHub.com** one, linked to the project. In the signing policy's pipeline policies, require GitHub-hosted runners:

     ```yaml
     github-build-policies:
       version: '1.0'
       runners:
         require_github_hosted: true
     ```

   - Default artifact configuration. GitHub delivers the artifact as a ZIP, so the root is `<zip-file>`:

     ```xml
     <?xml version="1.0" encoding="utf-8"?>
     <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
       <zip-file>
         <pe-file path="cardsift.exe" product-name="cardsift">
           <authenticode-sign/>
         </pe-file>
       </zip-file>
     </artifact-configuration>
     ```

     `product-name` makes SignPath refuse an exe whose product name isn't `cardsift` (it's set in `src/Cardsift.Cli/Cardsift.Cli.csproj`).
   - Create an API token for a user with the **submitter** role on the `release-signing` policy.
4. **In GitHub** (Settings of `powerwebsitepro/cardsift`):
   - Environments → New environment `signing`. Under deployment branches and tags, allow only tags matching `v*`. Add the secret `SIGNPATH_API_TOKEN` with the API token.
   - Secrets and variables → Actions → Variables: add `SIGNPATH_ORGANIZATION_ID` with the organization ID from SignPath. Setting this turns signing on.
5. **Release** as usual ([releasing.md](releasing.md)) and approve the signing request on SignPath.io when it appears.

## Checking a signature

In PowerShell:

```powershell
Get-AuthenticodeSignature cardsift.exe | Format-List Status, SignerCertificate
```

`Status` should be `Valid` and the signer `SignPath Foundation`. Or right-click the file → Properties → Digital Signatures.
