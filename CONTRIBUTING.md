# Contributing to cardsift

Thanks for helping. cardsift handles payment card data, so a few rules matter more than usual.

## The most important rule

**Never put real card data anywhere in this project**: not in code, tests, issues, pull requests, logs or
screenshots. Use published test card numbers (such as `4111111111111111`) or generated Luhn-valid numbers.

If you find real card data while testing, delete it and don't share it.

## Reporting a security problem

Don't open a public issue. Use private vulnerability reporting; see [SECURITY.md](SECURITY.md).

## Before you start

For anything bigger than a small fix, open an issue first so we can agree on the approach.
[docs/design.md](docs/design.md) explains the decisions behind cardsift; changes that go against them need a
good reason in the issue.

## Building and testing

You need Windows 10 or 11 and the .NET SDK version in [global.json](global.json).

```powershell
dotnet build
dotnet test
```

Other checks you can run:

| What | Command |
|---|---|
| Fuzz self-test | `dotnet run -c Release --project tests/Cardsift.Detection.Fuzz -- --self-test 100000`, and the same with `tests/Cardsift.Pdf.Fuzz` |
| Mutation testing | `dotnet tool restore`, then in `tests/Cardsift.Detection.Tests`: `dotnet stryker --config-file ../../stryker-config.json` |
| Benchmarks | `dotnet run -c Release --project benchmarks/Cardsift.Benchmarks -- --filter '*'` |

## Pull requests

- Keep each pull request small and about one thing.
- Branch from `main`.
- The description says **what** changed, **why**, **how it was tested** and the **risks**.
- Add or update tests. Detection changes need tests for chunk boundaries and for UTF-16.
- The build treats warnings as errors; fix warnings rather than suppressing them.
- A pull request that adds a runtime package must say which package, why it's needed, and who maintains it.
  Package versions are locked (`packages.lock.json`); commit the updated lock files.
- All checks must pass before review.

## Handling card data in code

- Never put a full card number in a `string` if you can avoid it; work with byte or digit buffers and build only
  the masked form. If a change needs a full number in a string, say so in the pull request.
- Clear buffers that held file data or digits when you're done with them, also when an error happens
  (`try`/`finally` with `CryptographicOperations.ZeroMemory`).
- Anything written to the report, console or log goes through `Redactor` or uses only masked values.

## License

By contributing, you agree that your contributions are licensed under the [Apache License 2.0](LICENSE).
