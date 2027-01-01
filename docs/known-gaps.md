# Known gaps

What cardsift doesn't scan or can't find yet. For what's planned, see the [roadmap](roadmap.md).

## Places it doesn't look

- **Other drives.** Only drive `C:\` is supported.
- **Cloud-only files.** OneDrive and Dropbox files that aren't on your computer aren't downloaded or scanned.
- **Files it can't open.** Locked files, such as `pagefile.sys` and the registry files, and files your account can't read are skipped.
- **Images, video, audio and fonts.** cardsift recognizes these by their contents, not their names, and counts them in the summary. Card numbers in photos, scans or call recordings aren't found.

## Card numbers it misses

- **Inside longer runs of digits**, such as fixed-width records.
- **With unusual grouping.** Spaces or dashes must follow a common card layout, such as 4-4-4-4, and can't be mixed.
- **EMV chip data**, and security codes, PINs, expiry dates or names on their own.

## Archives

ZIP files, formats built on ZIP (DOCX, XLSX, PPTX, JAR and others) and gzip files are opened. Plain `.tar` files aren't compressed, so they're scanned like any other file. These aren't opened:

- Other compressed archives: 7z, RAR, bzip2, xz, zstd and CAB.
- Archives more than one level down. A ZIP inside a ZIP is opened, but not a ZIP inside that one.
- ZIP files inside an archive that are larger than 64 MB.

Some entries inside an archive can't be read. The report lists them as `not_scanned` with one of these reasons:

| Reason | Meaning |
|---|---|
| `encrypted` | It needs a password. |
| `damaged` | It's damaged. |
| `unsupported_compression` | It uses a rare kind of compression. These are listed once per ZIP, with their number in `entries`. |
| `archive_too_large` | It expands more than any real archive can (a ZIP bomb). |

## Office documents

- **Word:** a card number split by a formatting change, such as a new font in the middle of it, isn't found.
- **Excel:** a card number typed as a number isn't found in full, because Excel keeps only 15 digits. Numbers entered as text are found.

## PDFs

- PDFs that need a password to open are searched only as raw bytes, and listed as `encrypted`. Those that only restrict printing or copying are read normally.
- PDFs over 64 MB, and PDFs attached to other PDFs, are searched only as raw bytes.
- Pages compressed in rare ways, such as RunLength, aren't read. They're listed as `unsupported_compression`.
- Text in some fonts can't be read, because the PDF doesn't say which characters the shapes stand for.
- Numbers with digits drawn far apart, such as one digit per box on a form, aren't found.

## Last-accessed dates

cardsift never changes file dates itself, but Windows can update a file's last-accessed date when it's read. The report's first line says whether that setting was on (`last_access_updates`). To check it yourself:

```powershell
fsutil behavior query disablelastaccess
```

If dates matter, for example in an incident investigation, make a forensic copy of the disk before scanning.
