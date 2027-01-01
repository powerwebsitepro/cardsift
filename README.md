# <picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-dark.svg"><img src="docs/assets/logo-light.svg" alt="" width="48" height="48" align="absmiddle"></picture> cardsift

cardsift is a free, open source command-line tool that scans a Windows computer for payment card numbers (PANs) and magnetic stripe data.

It looks inside text files, Office documents, PDFs and ZIP archives, and writes a report showing where each number was found. Full card numbers are never written to the report, the console or the logs.

## Why cardsift

Card numbers end up where nobody expects them: exports, logs, old backups, downloads. cardsift helps security teams, PCI assessors and anyone responsible for card data find them.

- **It only reads your files.** It never changes, moves or deletes them. The only files it writes are its own reports and logs.
- **It works offline.** Nothing is sent over the network, and there's no account or telemetry.
- **You can check what you run.** The code is public, and each release is built by GitHub Actions with a signed record you can verify.

## Download and verify

Download `cardsift.exe` from the [releases page](https://github.com/powerwebsitepro/cardsift/releases). It's a single file for 64-bit Windows 10 and 11, with nothing to install.

To check that GitHub Actions built your copy from this repository, use the [GitHub CLI](https://cli.github.com):

```powershell
gh attestation verify cardsift.exe --repo powerwebsitepro/cardsift
```

Without the GitHub CLI, compare the file's checksum with the one in `SHA256SUMS.txt` on the same page:

```powershell
(Get-FileHash cardsift.exe -Algorithm SHA256).Hash
```

cardsift isn't code-signed yet, so Windows SmartScreen may warn you the first time you run it.

## Quick start

Open PowerShell in the folder where you saved `cardsift.exe`, and try it on one folder first:

```powershell
.\cardsift.exe C:\Data
```

Then scan everything:

```powershell
.\cardsift.exe
```

A full scan can take from 30 minutes to a few hours. cardsift runs at low priority, so you can keep working. Press P to pause or Ctrl+C to stop.

At the end you get a summary like this (shortened):

```text
Scan complete.
  Files scanned:    412,907 (183.4 GB at 38.2 MB/s)
  Card data found:  4 in 3 files (2 high confidence, 1 low, 1 test number)
    C:\Users\pat\Documents\exports\orders.csv: 2 (first: 400012******9017, line 14)
    C:\Users\pat\Downloads\old-backup.bin: 1 (low confidence, first: 541234******1232, offset 5,120)
    C:\Users\pat\source\shop\PaymentTests.cs: 1 (test numbers, first: 411111******1111, line 40)
  Report:           C:\Users\pat\cardsift\reports\cardsift-20261206-214012.jsonl
```

The report lists every finding. To include files your account can't normally read, run PowerShell as administrator.

| Option | What it does |
|---|---|
| `--exclude C:\Temp` | Skips a folder. You can use it more than once. |
| `--fast` | Runs at normal priority, which is faster but can slow your computer down. |
| `--threads 1` | Sets how many files are read at once (2 by default, 4 with `--fast`). |

## What it finds

- **Card numbers**, written as one run of digits or grouped with spaces or dashes (`4111 1111 1111 1111`). Each one must match a card brand's number range and length, and pass the Luhn check.
- **Magnetic stripe data**, track 1 and track 2.

It looks for them in:

- **Text** of any kind, such as CSV files, logs, source code and database exports, in ASCII, UTF-8 or UTF-16.
- **Office documents**: Word, Excel and PowerPoint (DOCX, XLSX, PPTX).
- **PDFs**, including filled-in form fields and the OCR text of scanned documents.
- **ZIP and gzip archives**, including one archive inside another.
- **Other files**, such as old backups and program data, which are searched as raw bytes.

## Understanding the results

Each finding has a confidence level:

| Level | What it means |
|---|---|
| `high` | A card number in text, with a common length. Review these first. |
| `low` | Often an ID or random bytes, but it can be a real card number. For example, it was found in binary data or has an unusual length. |
| `test` | A published test number, such as `4111 1111 1111 1111`. |

The report also gives each finding's masked number, file path, and the file's owner, size and last-modified time. It's a JSON Lines file, with one record per line, saved in `%USERPROFILE%\cardsift\reports\`.

In scripts, use the exit code:

| Exit code | What it means |
|---|---|
| 0 | Nothing found |
| 1 | Card data found, at any level |
| 2 | Nothing found, but the scan was stopped early or some files had unexpected errors |
| 3 | Error |

Files that are locked or that your account can't read are skipped, and don't change the exit code. **Exit code 0 means nothing was found in the files cardsift could read**, not that the computer has no card data.

<a id="known-gaps"></a>

## What it doesn't find

- **Files on other drives.** Only drive `C:\` is scanned for now.
- **Cloud-only files** that OneDrive or Dropbox hasn't downloaded to your computer.
- **Card numbers in pictures or recordings.** Images, video and audio aren't scanned. A scanned PDF is searched only if it has OCR text.
- **Password-protected files**, such as encrypted ZIPs and PDFs that need a password to open.
- **Some archives**, such as 7z and RAR.
- **Card numbers inside longer runs of digits**, such as fixed-width records.

See the [full list of known gaps](docs/known-gaps.md) and [what's planned](docs/roadmap.md).

## Speed

Scan time depends mostly on your disk and antivirus. The default low-priority mode takes longer than `--fast`. See the [measurements](docs/speed.md).

## More information

- [Usage details](docs/usage.md): all options, the report format and how ratings work
- [Known gaps](docs/known-gaps.md)
- [Roadmap](docs/roadmap.md)
- [Design](docs/design.md)
- [Beta testing](docs/beta-testing.md)
- [Contributing](CONTRIBUTING.md)
- [Reporting a security problem](SECURITY.md)

## License

Apache 2.0. See [LICENSE](LICENSE).
