# Instructions for coding agents

cardsift finds payment card numbers in files. Read [CONTRIBUTING.md](CONTRIBUTING.md) before you change anything;
this file repeats only the rules that matter most and adds a few for agents.

## Card data

- **Never put real card data anywhere in this project**: not in code, tests, commits, issues, pull requests,
  logs or screenshots. Use published test card numbers (such as `4111111111111111`) or generated Luhn-valid
  numbers.
- Never copy a number that the scanner found in a real file into a test or a description. Write a generated
  number in the same context instead.
- Never commit or post file paths from a beta tester's PC. Name the public source of the file instead (the
  product or package it comes from).

## Building and testing

- The full solution builds on Windows 10 or 11 only; `Cardsift.Detection`, `Cardsift.Pdf` and
  their tests also build on Linux.
  Use the .NET SDK version in [global.json](global.json).
- Run `dotnet build` and `dotnet test` before you open a pull request. Warnings are errors: fix them, don't
  suppress them.
- Package versions are locked. If you change a package, commit the updated `packages.lock.json` files.
- Don't start a mutation-testing (Stryker) run unless asked: it takes up to three hours. The nightly workflow
  runs it.

## Changing code

- Read [docs/design.md](docs/design.md) first. Before you change how a number is rated, also read
  [docs/look-alikes.md](docs/look-alikes.md); each row there has a test in `LookAlikeTests.cs`.
- Detection changes need tests for chunk boundaries and for UTF-16.
- Work with byte or digit buffers, not strings holding full card numbers. Clear buffers in a `finally` block
  with `CryptographicOperations.ZeroMemory`.
- Anything written to the report, console or log goes through `Redactor` or uses only masked values.

## Pull requests

- Keep each pull request small and about one thing.
- The description says **what** changed, **why**, **how it was tested** and the **risks**.
