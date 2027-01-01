# Usage details

For a first scan, see [Quick start](../README.md#quick-start).

## Options

```text
cardsift.exe [options] [folder or file ...]
```

With no folder or file, cardsift scans all of `C:\`.

| Option | What it does |
|---|---|
| `--exclude <path>` | Skips a folder or file. Can be repeated. |
| `--fast` | Runs at normal priority instead of low priority. |
| `--threads <n>` | Reads up to `n` files at once, from 1 to 16. The default is 2, or 4 with `--fast`. |
| `--version` | Shows the version. |
| `-h`, `--help` | Shows the help. |

## While it scans

- One line shows the progress, the estimated time left and the current file. The estimate appears after at least 30 seconds.
- Press P to pause and P again to resume. Ctrl+C stops the scan and still writes the summary.
- Windows won't go to sleep for being idle. Closing a laptop's lid still puts it to sleep, and the scan carries on when it wakes.

## Running as administrator

As administrator, cardsift uses Windows backup rights, read-only, to scan files that even administrators can't normally open. Without administrator rights, it skips files your account can't read.

## How cardsift recognizes a card number

A number must have 12 to 19 digits, match a card brand's number range and length, and pass the Luhn check.

The [Luhn check](https://en.wikipedia.org/wiki/Luhn_algorithm) is a simple sum over the digits that catches typing mistakes. Every card number cardsift looks for passes it, but so does about 1 in 10 random numbers. That's why some findings aren't real cards.

## Confidence levels

A finding is `high` unless one of these rules applies. The report lists the rules in `evidence`.

| Rule | Level | When it applies |
|---|---|---|
| `test_number` | `test` | It's a published test number. |
| `binary` | `low` | It was found in binary data. |
| `unusual_length` | `low` | It has 12, 13 or 17–19 digits. |
| `hyphenated_word` | `low` | It's joined to a word by a hyphen, such as `order-…`. |
| `number_list` | `low` | It's part of a list of numbers, such as `1234 4111 1111 1111 1111`. |
| `id_prefix` | `low` | It comes right after `:::` or a random seed call, such as `seed(`. |

A test number stays `test` even if other rules apply.

## The report

Each scan writes a new report to `%USERPROFILE%\cardsift\reports\` and a log to `%USERPROFILE%\cardsift\logs\`. cardsift never deletes old ones, and never scans that folder or its own `cardsift.exe`.

Each line is one JSON record with a `type`:

| Type | What it holds |
|---|---|
| `scan` | The first line: version, start time, and what was scanned and excluded. |
| `finding` | One match. |
| `not_scanned` | A file that was skipped, and the `reason`. |
| `scan_error` | A file that caused an unexpected error. |
| `summary` | The last line: end time, status and totals. If it's missing, the scan didn't finish. |

A `finding` has these fields:

| Field | What it holds |
|---|---|
| `level`, `evidence` | The confidence level and the rules behind it. |
| `kind` | `pan`, `track1` or `track2`. |
| `masked`, `brand` | The masked number and its card brand. |
| `path` | The file. |
| `entry` | The place inside an archive or PDF, such as `docs/a.csv` or `page 3`. |
| `line` or `offset` | The line number in text, or the byte position in binary data. |
| `encoding` | The text encoding. |
| `modified`, `size`, `owner` | Details of the file. |

To list only the high-confidence findings, put your report's name in this PowerShell command:

```powershell
Get-Content "$env:USERPROFILE\cardsift\reports\cardsift-20261206-214012.jsonl" -Encoding utf8 | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.level -eq 'high' } | Select-Object masked, path, entry, line
```
