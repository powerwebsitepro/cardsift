# cardsift design

cardsift is a command-line scanner that finds payment card numbers (PANs) and magnetic stripe track 1 and track 2 data in files on a Windows computer. It reports where it found them without ever writing a full card number anywhere.

This document records the design decisions for the first phase, why each was made, the options that were considered and what is planned for later.

Status: **Phase 1 complete**: the MVP is released. See [Releases](https://github.com/powerwebsitepro/cardsift/releases) for the latest version.

---

## 1. Goals

| Goal | Meaning |
|---|---|
| A finished, working tool | Phase 1 ends with a released, documented tool that does one job well. |
| A hard problem done carefully | Correct detection across encodings and chunk boundaries, safe handling of sensitive data in memory and output, and predictable behaviour on a real Windows disk. |
| Get the MVP to beta fast | Features that are not needed for a useful first scan wait until after beta. |

Non-goals for phase 1: a GUI, other drives or network shares, Linux, archive and Office file parsing, false-positive scoring.

---

## 2. Scope of the MVP

### 2.1 What is detected

| Detected in v1 | Not in v1 |
|---|---|
| PANs written as one digit run, or grouped with spaces or dashes | PANs inside longer digit runs (see 2.2) |
| Track 1 data, with or without the `%` and `?` sentinels | EMV "track 2 equivalent" data (`D` separator, hex) — planned for v2 |
| Track 2 data, with or without the `;` and `?` sentinels | Standalone CVV, PIN, expiry dates or cardholder names |

A candidate PAN must pass all of these checks:

1. **Length** 12–19 digits.
2. **Brand / IIN range** from a built-in table (Visa, Mastercard, American Express, Discover, JCB, Diners Club, UnionPay, Maestro and others). Unknown prefixes are rejected.
3. **Brand length**: the length must be valid for that brand.
4. **Luhn check digit.**
5. **Grouping**: separators are allowed only in common layouts (4-4-4-4, 4-4-4-4-3, 4-6-5 for Amex, 4-6-4 for Diners) and must be one kind (all spaces or all dashes).
6. **Boundaries**: the number must not be joined to a letter, digit or underscore on either side.
7. **Not part of a decimal**: digits right after a decimal point that follows a digit (`0.4111111111111111`), or right before a decimal point followed by a digit (`4111111111111111.25`), are a decimal number, not a card number. Found on a real PC: machine-learning model weights and other data files hold thousands of long decimals, and about one in ten of their fraction parts passes the other checks. Minified code drops the leading zero (`[-.4111111111111111,.5]`), so a dot right before the digits also counts when it follows a sign, comma, bracket, `=`, `:` or a space. A dot after a letter (`no.4111…`) or another dot (`...4111…`) doesn't count, and neither does a dot with no digit on the other side, so a number at the end of a sentence (`card 4111111111111111.`) is still found. Only `.` is treated as a decimal point: a comma also separates CSV fields, where a card number can follow another number.

**Track 1:** `%B` + PAN + `^` + name + `^` + YYMM expiry + 3-digit service code + discretionary data + `?`.
**Track 2:** `;` + PAN + `=` + YYMM expiry + 3-digit service code + discretionary data + `?`.
Sentinels are optional. The PAN inside track data must pass the same checks as a plain PAN.

Two extra checks on track data reduce false positives: the expiry month must be 01–12, and the first digit of the service code must be 1, 2, 5, 6, 7 or 9 (the values the card standards allow). Real cards always pass both. Options considered: checking only the layout — rejected because more random digit strings would be reported as track data.

#### Confidence levels

Owner decision. Every finding gets a level, so real card data stands out from look-alikes:

| Level | Rule |
|---|---|
| `test` | The whole number is on a short list of test numbers that card brands and processors (Stripe, Braintree, PayPal, Authorize.net) publish, such as `4111111111111111`. Only numbers known to be published are listed: marking a real card as `test` would hide it. The full number is compared, because a real card can share the first 6 and last 4 digits with a test number. |
| `low` | Found in binary data (no line number); 12, 13 or 17–19 digits long; joined to a word by a hyphen (`VATIT-…`, `order-…`: a letter, digit or underscore, then `-`, then the number); a grouped number with another group of exactly four digits right before or after it, with the same separator (`1234 4111 1111 1111 1111`: a list of numbers), or in one of a PDF's own lists of numbers (see below); or right after `:::` or a random seed call, `rng(` or `seed(` in any case (`UTCAllow:::…`, `default_rng(…`, `random.seed(…`), with nothing in between. Long database IDs, hashes and random bytes produce most false positives, and real cards rarely have these lengths or prefixes. |
| `high` | Everything else: a card number in text, 14–16 digits. |

All levels are reported and count as card data found (exit code 1): a low-confidence finding can still be real, and the exit code must not hide it. Considered: dropping low-confidence findings — rejected for that reason. The first full scan of a developer PC had 5,560 findings; most were in binary caches, ISO files, long IDs and the developer's own test data, which this rule rates `low` or `test`. A re-check of that scan left 27 `high` findings; the main remaining look-alike was certificate organization identifiers (`VATIT-` plus 15 digits) in Acrobat's address book, hence the hyphen rule. A hyphen after a space or at the start of a line (a list item, a minus sign) doesn't count. The second full scan's remaining non-test `high` findings were a list of PDF object numbers in the same address book (`/Certs[1234 5678 9012 3456 7890]`) and minified decimals (`,.123…`, fixed by the decimal rule); hence the list rule. A security code (3 digits), an expiry date (`12/25`), a 5-digit number or a group on the next line doesn't count as a list. Full scans of two PCs then found 64-bit hex IDs with no letters in Windows diagnostics settings (`UTCAllow:::<id>`) and random seeds in SciPy (`default_rng(<seed>)`); hence the `:::` and seed-call rule (owner decision, December 2026). The first full scan that opened PDFs found three more lists of numbers, which PDF files hold for themselves and no reader shows (December 2026): a font's **width table**, where four glyph numbers and widths stand between two arrays (`/W[3[250 333]4111 4112 500 4113[600]]`); **structure lists** of marked-content numbers (`/K[4111 4112 4113 4114]`, or after an object reference in the list: `25 0 R 4111 4112 4113 4114`); and the **position table** at the start of an object stream (`3055 104200 3056 104377`: object numbers and positions, which look like a 4-6-4 Diners Club number). They're rated `low` as `number_list`. The first two are recognized by the text around the number, in any file: `/K[` or a digit and ` 0 R` before it, or `[` and a digit after it and `/W[` or a digit and `]` before it, with at most one space or line break in between. Brackets alone don't count (`[card]4111 1111 1111 1111[/card]` stays `high`). The third looks like any row of numbers, so it's not a rule about the text: the PDF reader knows where the table ends (`/First`), and only numbers before that are rated `low`. Known gap: in an object stream that isn't compressed, or one read without locked memory, the table isn't recognized and such a number stays `high`. Considered: not reporting these at all — rejected for the same reason as other low-confidence findings; and rating a 4-6-4 number next to a 6-digit group `low` everywhere — rejected because it would also apply to card numbers in ordinary text. Considered and set aside for now: rating numbers in a URL path low (Sentry project IDs, video IDs), because a web app that puts card numbers in URL paths is a leak cardsift should flag; and context words before the number (`CNPJ`, `GTIN`, `account`), which need a longer look-back and haven't been seen in scans yet. Considered: also rating pipe-separated values (`12|3456|4111…`) `low` — rejected because pipe-delimited exports are a common way real card data is stored.

### 2.2 Known gaps (documented in [known-gaps.md](known-gaps.md))

- **PANs embedded in longer digit runs**, for example fixed-width batch records. These are skipped in v1 because without the record layout almost every long digit run contains a Luhn-valid substring. A later version may detect fixed-width record structure.
- **ZIP files** (and every format built on it: DOCX, XLSX, PPTX, JAR, APK, NuGet packages, VSIX, ...) are recognized by their first bytes and **opened**: each entry is read and scanned (owner decision, December 2026; see "ZIP files" below).
- **gzip files** (`.gz`, `.tgz`) are recognized by their first bytes and **decompressed and scanned** (owner decision, December 2026; see "gzip files" below).
- **PDF files** are recognized by their first bytes and **opened**: the text of each page is rebuilt and scanned, as are the other compressed streams (owner decision, December 2026; see "PDF files" below). Encrypted PDFs that open without a password are decrypted first. PDFs inside ZIP and gzip files (DOCX and XLSX included) are opened too. Known gaps: encrypted PDFs that need a password (read raw only, listed as `encrypted`), PDFs over 64 MB and PDFs inside PDFs (read raw, listed as `container`), pages compressed with filters other than Flate, LZW and ASCII85 (listed as `unsupported_compression`), text in a composite font without a `/ToUnicode` map, and text whose digits are drawn far apart (for example one digit per box on a form).
- **Other compressed archives** (7z; RAR; bzip2; xz; zstd; CAB; a spanned ZIP, which is one part of a set) are recognized by their first bytes, whatever their name, and skipped after the first read, like images: their compressed bytes hold no readable card numbers, only false positives, and opening them is a later phase. **tar** is not treated as an archive: it stores files byte for byte, so a raw scan finds card numbers in the files inside (a `.tar.gz` is decompressed and its tar scanned the same way). Archives (and PDFs that aren't opened) are listed in the report as `not_scanned` with reason `container` and counted separately (`containers` in the summary). Because this is a known gap and almost every PC has such files, **they do not make the scan incomplete** and don't change the exit code. Options considered: counting them as not scanned (exit code 2 on almost every real scan) — rejected so that exit code 2 points to a problem the user can act on.

  **ZIP files** (owner decisions, December 2026):
  - Each entry is decompressed into the same locked read buffer as a file and gets its own detection session, so a number never runs from one entry into the next, and its line or offset counts from the start of the entry. The report keeps `path` as the ZIP file (its modified time, size and owner are the ZIP's) and adds `entry`, the path inside it (`docs/orders.csv`). The console shows `C:\backup.zip > docs/orders.csv`. Considered: one combined path (`C:\backup.zip!/docs/orders.csv`) — rejected so the file details stay true to the file and tools can still group by file.
  - Entries are checked like files: images, video, audio and fonts inside a ZIP are skipped (not counted); a PDF is opened like one on disk (see "PDFs inside archives" under "PDF files"); a ZIP or gzip file inside (a ZIP or DOCX inside a ZIP, a `.tgz`, ...) is opened, one level deep (see "Archives inside archives" below); other archives inside are listed as `container` with their `entry`.
  - An entry protected by a password is listed as `encrypted`; entries compressed with a method .NET can't decompress (LZMA, bzip2, zstd, PPMd, or an app's own) as one `unsupported_compression` record per ZIP, with the first such entry as `entry` and their number as `entries` (some apps keep their data in ZIPs of thousands of entries in their own method); corrupt data or a wrong checksum as `damaged`, with the text before the damage scanned (see "Damaged data" below), and the next entry is still read. A ZIP that can't be read at all (cut short, not really a ZIP) is listed as `damaged` with no entry. Like other files not scanned, none of these makes the scan incomplete: partial downloads and password-protected ZIPs are common.
  - **ZIP bombs:** reading a ZIP stops once its entries have expanded to 1,100 times the file's size, and the ZIP is listed as `archive_too_large` (no entry). Deflate can't expand data by more than about 1,032 times, so no real ZIP reaches the limit (a test with 32 MB of zeros confirms it); bombs whose entries share the same compressed data go far past it. Memory isn't the risk, because entries are read a small block at a time; a scan that never ends is. Deflate64, which Windows uses for very large ZIPs, can expand more; such a ZIP would have to hold almost nothing but repeated bytes to hit the limit.
  - **Damaged data:** when a read runs into corrupt compressed data, .NET throws away everything that read produced, up to 1 MB for a 1 MB read. So compressed entries, gzip files and the compressed streams of a PDF are read 4 KB at a time and passed to the detector in 64 KB blocks. When a read fails, everything read before it is scanned as if the entry ended there, so at most the last 4 KB before the damage are missed. In a damaged entry that holds a gzip file, that's 8 KB of the gzip file's own, compressed data. The same goes for the text before a disk read error or the ZIP bomb limit. After a disk read error, what was read before it still counts in the summary, and the archive counts as opened if anything in it could be read. A number cut off by the damage is rated like one at the end of a file. Entries stored uncompressed are still read 1 MB at a time: there's nothing to decompress that could fail, and 4 KB disk reads made a ZIP of large ones 45% slower to scan. Considered: taking what the failed read left in the buffer — rejected because the decompressor also writes a few bytes past the good text, and there's no telling where that ends.
  - All formats built on ZIP are opened, including programs (JAR, APK) and packages (`.nupkg`, VSIX), in line with the decision to scan programs. Measured on a developer's NuGet folder (1.9 GB, 263 packages, files already in the Windows file cache, `--fast`): 1–2 s before, 4 s after, because each package's contents are also unpacked next to it and so are now scanned twice. Considered: a `--no-archives` option — not added until a full scan shows it's needed.
  - Office files: card numbers typed in a Word document are found in `word/document.xml`, unless Word split the number across formatting runs (for example after a spelling check or a change of font in the middle of it). In Excel, a card number typed as a number keeps only 15 significant digits in the file, so it is already wrong there; numbers entered as text (the usual way, in `xl/sharedStrings.xml`) are found.

  **gzip files** (owner decisions, December 2026):
  - A gzip file holds one compressed file, so it's decompressed into the locked read buffer and scanned like that file, with the same Deflate decompressor as ZIP files (and the same exception in section 5). Findings have **no `entry`**: the path already says where they are, and lines and offsets count in the decompressed data. Considered: the original file name some gzip files store in their header as the `entry` — rejected because it's optional, .NET doesn't expose it, and reading it would mean parsing an untrusted header by hand.
  - What's inside is checked like a ZIP entry: a `.tgz` holds tar, which is scanned raw, so card numbers in the files inside are found (without their names); images, video, audio and fonts are skipped; a PDF (`.pdf.gz`) is opened; a ZIP or gzip file inside (`.zip.gz`) is opened, one level deep, like one inside a ZIP; other archives inside are listed as `container`. A gzip file made of several parts joined together (`cat a.gz b.gz`) is read as one.
  - gzip files are counted with ZIP files: `archives_opened`, with one file inside each in `archive_entries_scanned`. The console line is `Archives:` (it was `ZIP files:`).
  - Corrupt data or a wrong checksum is listed as `damaged` (no entry); what was read before that point is scanned (see "Damaged data" under "ZIP files"); the checksum comes last, so a wrong one costs at most the last 4 KB. A file that can't be decompressed at all (only the signature is right) is `damaged` and not counted as scanned. A file cut short, such as a partial download, is scanned up to the cut: .NET reads the missing end as the end of the data. The ZIP bomb limit (1,100 times the file's size) applies too.
  - Speed: few files on a Windows PC are gzip. On the owner's PC, the folders most likely to have them (user profile, `ProgramData`, `Program Files`, Windows logs) held 1,111 gzip files, 20 MB in all, 954 of them in PostgreSQL's folder. Scanning that folder (1.2 GB, files already in the Windows file cache, `--fast`) took 3 s before and after; its containers went from 956 to 2.

  **Archives inside archives** (owner decisions, December 2026):
  - A ZIP or gzip file inside a ZIP or gzip file is opened, **one level deep**: an archive inside that one is listed as `container`. This also stops bombs made of archives inside archives (like 42.zip) at the second level, and everything counts against the same expansion limit, 1,100 times the size of the file on disk.
  - .NET can only open a ZIP from a stream it can seek in, and a ZIP entry's stream can't seek, even when the entry is stored uncompressed. So a ZIP inside is first decompressed into a **second buffer** of its own, locked in RAM, excluded from crash dumps and cleared when done, like the read buffer (section 5), and opened from there; its files are then read through the read buffer as usual. The buffer is created for each ZIP inside and freed after it. Without it, .NET would copy the inner ZIP into ordinary memory itself. Considered: reading uncompressed ZIPs inside in place in the file, without a second buffer — rejected because only a minority are uncompressed (2 of 6 on the owner's PC) and it would add a second way of reading ZIPs.
  - **Size limit: 64 MB** for a ZIP inside (decompressed). A larger one is listed as `container`. The buffer starts at twice what the first read gave and doubles as data arrives, so a scan locks up to 64 MB more per scanning thread, only while it reads one (and the old buffer too, up to 32 MB, for the moment it takes to move to a bigger one). The size the ZIP states for the entry isn't used: it can be false, and 300 tiny entries that each claimed 64 MB took 7 s to scan, because that much was allocated and locked for each. The copy is made 4 KB at a time, because .NET throws away all that a read produced when it runs into corrupt data. A gzip file inside is decompressed as it's read, so it has no size limit; only its first read is kept in a small locked buffer.
  - **If Windows won't lock the buffer**, the archive inside is listed as `container` rather than read into memory that could be written to the page file, and the log says so.
  - Names: an entry in a ZIP inside a ZIP is `inner.zip > docs/a.csv`, and the console shows `C:\outer.zip > inner.zip > docs/a.csv`. A gzip file adds no name of its own: the file in `logs/app.log.gz` inside a ZIP is just `logs/app.log.gz`, and the entries of a ZIP inside a `.zip.gz` on disk have their own names only. Considered: `inner.zip/docs/a.csv` — rejected because it can't be told apart from a folder named `inner.zip`.
  - Archives inside count in `archives_opened` and their files in `archive_entries_scanned`; the archive inside itself isn't counted as a file scanned.
  - On the owner's PC (user profile, `Program Files`, `ProgramData`), 6 of 820 ZIP-based files held another archive (3 ZIP, 3 XLSX; the largest 19 MB); none held a gzip file. Other PCs (backups of backups, Java WAR files with JARs inside) may have more.

  **PDF files** (owner decisions, December 2026):
  - Why decompressing isn't enough: a page printed to PDF by Edge (Chrome's engine, which writes most browser-saved receipts) stores `4111 1111 1111 1111` as glyph numbers of a font subset (`<0014>` for "1"), and draws runs of the same digit as separate strings. Neither the raw file nor the decompressed page has the digits as text. So cardsift **rebuilds each page's text**: it runs the page's text operators (ISO 32000-1, section 9.4), turns codes into characters with the font's `/ToUnicode` map or, for a simple font without one, its `/Encoding` (WinAnsi, MacRoman, Standard, `/Differences`), and uses the glyph widths to tell where the next glyph starts: a space where it starts more than a fifth of the font size to the right of where the last one ended (or well to its left), a line break where it's off the line by more than half the font size. A number drawn one digit or one group at a time comes out whole; two numbers in table columns stay apart.
  - **Own reader, not a library** (owner decision): a PDF library would copy page text, which is card data, into memory that isn't locked or cleared (section 5), and would add a large dependency that parses untrusted files. Only text is needed, not layout or rendering. Considered: PdfPig — rejected for those reasons.
  - Objects are found by reading the file from start to end, not through the cross-reference table, so damaged files and files with incremental updates are still read; where an object is defined more than once, the later definition wins. Objects in object streams (section 7.5.7) are added too. Nesting is limited (32 levels for objects, 8 for forms drawing forms, 2,000 forms per page, annotation appearances included, and 2,000 annotations per page, each read once however often the page lists it) so a crafted file can't overflow the stack or loop. If the file can't be parsed at all, or its object streams are a bomb, the whole file is read raw first, as before, so nothing is lost to a parser problem; it's then listed as `damaged` (or `archive_too_large`). If the parser fails later, while pages or other streams are read, that PDF stops there and is listed as `damaged` too: what was found before stays, and the rest of the archive it's in is still read. Either way the exception goes to the log, because it can be a bug in cardsift.
  - **Three passes**, each with its own detection session: (1) the file raw, as before, with the streams compressed in a way cardsift decodes (see "Filters" below), the page contents, and uncompressed forms and annotation appearances fed as spaces (offsets stay those of the file; compressed bytes only give false positives, and page text would otherwise be found twice); findings have no `entry`. (2) The text of each page, including the forms it draws and its annotations' appearances (filled-in form fields): `entry` `page 3`, lines counted in the rebuilt text. Text drawn invisibly, such as the OCR layer of a scanned document, is included. (3) Every other stream left out of pass 1 (compressed, or a form no page draws), decoded and read like a ZIP entry (form field values in object streams, metadata, attached files; an attached ZIP is opened as an archive inside): `entry` `object 12`. Images, fonts and cross-reference streams are skipped. Content replaced by an incremental update isn't a page any more, so it's read in pass 3: a number "deleted" that way is still found.
  - **Memory:** a PDF up to **64 MB** is read whole into a locked buffer, because its objects point at each other across the file; decoded page and form content goes into more locked buffers (up to 64 MB each, created when needed and cleared after), and the text into the read buffer. Fonts and CMaps hold no card data and are read into ordinary memory, cleared after use. Looking up a glyph's code, text and width is a binary search over the font's ranges, because the file decides how many ranges and glyphs there are; fonts share a parsed width table like a CMap; one glyph gives at most 512 bytes of UTF-16 text, the most the PDF standard allows, and the rest is left out; Ctrl+C and pause are checked at each glyph. A larger PDF, or one Windows won't lock memory for, is read raw and listed as `container`, as before; the log says when memory couldn't be locked. Considered: reading pages from the file without holding all of it — rejected because a page's objects can be anywhere in the file, and 64 MB covers almost every PDF.
  - Streams count against the same expansion limit as a ZIP file (`archive_too_large`) the first time they're decompressed, font CMaps included (which don't count as bytes scanned). The first copy of an uncompressed stream doesn't count: its bytes are part of the PDF, and streams don't overlap. **Font CMaps** are decoded once per PDF, and the parsed map is kept until the PDF is done and used for every font that shares it; one that can't be decoded (damaged, too large, another filter) is remembered too, so thousands of fonts that point at it cost no more than one. **Streams used again** (a letterhead form drawn on every page, or content that pages share) are decoded or copied again each time, and that counts against a **limit of its own**, as large as the expansion limit and shared by everything in the file on disk, so the work stays in proportion to the file's size (at most twice what the expansion limit alone allows). Repeats hold nothing new, so past that limit only they are left out: the rest of each page, every font's map, and every stream not read yet, is still read, and the PDF is listed once as `archive_too_large`. Considered: one limit for both — rejected because one valid PDF that draws the same form on a thousand pages then stopped the rest of its ZIP from being read; a limit for each PDF — rejected because an archive of many PDFs would multiply the work; and counting shared CMaps as repeats — rejected because a font without its map can't be read, so one repetitive PDF made cardsift miss the text of fonts that share a map, in every later PDF too. Content that fails to decompress is read up to the damage (Flate data that asks for a preset dictionary, which PDF can't give, is damaged from the start); pages and streams with damaged data are listed once per PDF as `damaged` with the number of different pages and streams as `entries`, and pages compressed with another filter (RunLength, ...) as `unsupported_compression`, the same way. An object stream compressed another way is listed as `unsupported_compression` under its `object 12` entry. One too large for locked memory, or one Windows won't lock memory for, is still read in pass 3, but the pages and objects in it are missed, so the PDF is listed once as `container` without an entry. A page or form that can't be decoded into locked memory is listed as `container` for its page and read in pass 3 instead.
  - **Filters** (December 2026): Flate, LZW and ASCII85 are decoded, and ASCII85 around LZW or Flate, for pages, forms, object streams, font CMaps and the other streams alike. LZW (with `/EarlyChange`) and ASCII85 are cardsift's own small decoders (`PdfDecoders.cs`), because .NET has none. They give everything before damaged data, so nothing before it is missed; data that ends without its end marker isn't damage. Any other filter or chain is still `unsupported_compression`. Only ASCII85 may come before a decompressor: it expands data at most 4 times, so the work of a chain stays in proportion to the file. Considered: any chain of known filters — rejected because the expansion limit counts what comes out at the end, so a Flate bomb that the next filter turns into nothing wouldn't count. LZW data, and data in a chain, that also went through a predictor isn't decoded: predictors are for images and cross-reference data.
  - **Encrypted PDFs** (owner decision, December 2026): most encrypted PDFs (bank statements, invoices, certificates) only restrict printing, copying or editing: their user password is empty, so any viewer opens them without asking. cardsift does what a viewer does with the standard security handler (ISO 32000-1, section 7.6.3, and ISO 32000-2 for 256-bit AES): RC4 (40 to 128-bit), 128-bit AES and 256-bit AES (revisions 5 and 6), with crypt filters, `/EncryptMetadata false` and the `Identity` filter. Every encrypted string and stream is **decrypted in place, in the locked copy of the file**, before anything else is read, so the three passes work as for any other PDF; strings come out where they were (padded with spaces), so pass 1 reads form field values and other strings in plain text, and offsets stay those of the file. Decrypted AES data goes through the read buffer on its way back. Not decrypted: the encryption dictionary, cross-reference streams, a signature's `/Contents`, and streams with their own crypt filter. A PDF that needs a password, uses another handler (certificates, an app's own), or has a cipher its key doesn't fit (256-bit AES comes with `/V 5` only), is read raw only and listed as `encrypted`. Considered: trying an empty owner password too — not done, because a file with an empty owner password and a non-empty user password is rare. On the owner's PC, all 25 encrypted PDFs (RC4 40 and 128-bit, 128 and 256-bit AES) opened this way, with no damaged streams.
  - Counts: `pdfs_opened` and `pdf_pages_scanned` (pages whose content or an annotation was read) in the summary, a `PDFs:` line on the console; PDFs aren't counted as containers any more.
  - **PDFs inside archives** (December 2026): a PDF in a ZIP file (DOCX, XLSX and the rest included) or a gzip file is opened like one on disk, with the same three passes, limits and fallbacks. Like a ZIP inside (see "Archives inside archives"), it's first decompressed into a locked buffer of its own, up to 64 MB and growing as data arrives, because the reader jumps around in the file and an entry's stream can't seek. The entry of each page or stream has the PDF's entry in front: `docs/statement.pdf > page 3`, `docs/statement.pdf > object 12`, `inner.zip > docs/statement.pdf > page 3`; findings of the raw pass, and problems with the whole PDF (`damaged`, `encrypted`, `container`), have the PDF's own entry. A gzip file adds no name, so a `.pdf.gz` on disk has entries `page 3`, as a PDF on disk does.
    - A PDF isn't an archive level: it's opened wherever an entry is read, also in a ZIP inside a ZIP. What's attached to it counts as being in the archive the PDF is in, so a ZIP attached to a PDF in a ZIP on disk is opened as an archive inside, and one attached to a PDF in a ZIP inside is listed as `container`. A PDF inside a PDF (attached to it, or in a ZIP attached to it) is still read raw and listed as `container`: one PDF is read at a time. So a scanning thread holds at most one ZIP inside and one PDF, with its decoded content, in locked memory at once. Considered: counting a PDF as a level, so a PDF in a ZIP inside isn't opened — rejected because the levels limit archive bombs, and a PDF's streams already count against the expansion limit.
    - The PDF's decompressed bytes and its decoded streams count against the expansion limit of the file on disk. Past it, the archive stops and is listed as `archive_too_large` (no entry); what was copied of a PDF that passes it while it's decompressed is read raw first, and so is a PDF whose object streams pass it, as on disk. Pages' content and forms used again count against the limit on repeats, which all the PDFs in the file on disk share: a PDF that passes it is listed as `archive_too_large` with its entry, and the archive goes on with the next entry. Known gap: compression on top of compression can pass Deflate's 1,032 times, so a PDF with a great many pages that are each almost nothing but repeated bytes can still pass the expansion limit on first reads alone and stop the archive (1,000 pages of 60 KB of one repeated line did; the same pages with varied drawing operators expanded about 300 times, well within the limit).
    - A PDF entry over 64 MB, or one Windows won't lock memory for, is read raw and listed as `container` with its entry, as before; the log says when memory couldn't be locked. If the entry's compressed data is corrupt, the part before the damage is opened as the PDF and the entry is listed as `damaged`, as any other entry's start is read. If the file on disk can't be read any further, what was copied is read raw and the error is reported for the file. A PDF the parser can't make sense of is read raw and listed as `damaged`, as on disk; one it fails on later is listed the same way, and the next entry is read.
    - Counts: each PDF opened inside an archive counts in `pdfs_opened` and its pages in `pdf_pages_scanned`; the PDF also counts as one of the archive's `archive_entries_scanned`. Encrypted ones that need a password, and ones read raw, count as entries but not as PDFs opened.
  - On the owner's PC, the 28 PDFs that came with installed programs (109 pages) read without errors or damage, and their rebuilt text was clean after one fix: Acrobat and InDesign give a simple font's `/ToUnicode` map a 2-byte code space, so a simple font's codes are always read as 1 byte.
- **Image files** (JPEG, PNG, GIF, BMP, TIFF and the camera raw formats built on it, Canon CR3, Olympus ORF, Panasonic RW2, Fujifilm RAF, WebP, ICO, ICNS, HEIC, AVIF, Photoshop PSD/PSB, JPEG 2000, JPEG XL, JPEG XR, DDS textures, OpenEXR) are recognized by their first bytes, whatever their name, and not scanned: their compressed pixel data gives false positives, and finding card numbers in pictures needs OCR, which is a later phase. Only the first read is made; those bytes never reach the detector and are cleared. Images are counted (`images_skipped` in the summary) but not listed, because a Windows PC has tens of thousands of them (icons, app assets). The checks are strict enough that a text file never matches (for example, `BM` alone doesn't make a BMP). A file renamed to `.jpg` is still scanned unless its bytes really are an image.
- **Video files** (MP4, MOV, M4V, 3GP, MKV, WebM, AVI, WMV, FLV, MPEG program and transport streams, RealMedia) are skipped the same way, for the same reasons, and counted as `videos_skipped`; they are also often gigabytes each. Signatures start with a byte text never starts with (`0x00`, `0x1A`, `0x30 0x26`...) or need several fields to agree: MP4-family files need a plausible first box size, `ftyp` and a video brand (HEIF/AVIF image brands and the M4A audio brand don't count); transport streams need the sync byte at four packet starts in a row and a `0` byte in the first packet, so fixed-width text records starting with `G` don't match.
- **Audio files** (MP3 with or without an ID3 tag, AAC, WAV, AIFF, FLAC, Ogg, MIDI, AMR, M4A/M4B) are skipped the same way and counted as `audio_skipped`; card numbers in recordings would need speech recognition. MPEG audio frames start with `0xFF`, which UTF-8 text never contains; layer I frames are left out because their header can be `FF FE`, the UTF-16 byte order mark, so UTF-16 text is still scanned. WMA shares its container with WMV and is counted as video; Ogg Theora video is counted as audio.
- **Font files** (TrueType, OpenType, font collections, WOFF, WOFF2, EOT, PostScript Type 1 PFB) are skipped the same way and counted as `fonts_skipped`: they hold glyph outlines and tables, never text someone typed. TrueType/OpenType files need a table count and `entrySelector` that agree (both have a `0` high byte, which text never has); `searchRange` and `rangeShift` aren't checked because some fonts that ship with Windows, such as Corbel, have them wrong. A test checks every font installed with Windows.
- **Programs** (EXE, DLL, SYS, `.class`, `.pyc`) are scanned. On the owner's PC they were about 60 GB of 303 GB (about 50 minutes of a full scan), and findings in them are rated `low` as binary data. Considered: skipping genuine programs, recognized by their contents — rejected by the owner: a program can carry a hard-coded card number, and a complete scan matters more than the time saved.
- **Cloud-only placeholder files** are never downloaded (see 2.4).
- **Other encodings** (UTF-32, EBCDIC, code pages that are not ASCII-compatible) are not decoded.

### 2.3 What is scanned

| Decision | Reason | Options considered |
|---|---|---|
| Default with no arguments: **the whole of `C:\`** | A card data scan is only useful if it covers the disk. | Current folder only; user profile only. |
| The user may name **folders or files instead**, on `C:\` only | Narrow scans for testing and follow-up. | All drives in v1 — rejected to reach beta sooner. |
| Other drives and network drives | Later phase. | |
| `--exclude <path>` (repeatable), recorded in the report | The user decides what to skip and the report shows it. | Built-in skip lists. |
| **Nothing is skipped automatically**, not even `C:\Windows` | Card data turns up in unexpected places; silent skips make results untrustworthy. | Skip system folders by default. |
| The `%USERPROFILE%\cardsift` folder is always skipped and recorded as an exclusion | The scanner must not find its own reports. | Refuse to write a report inside a scanned folder — rejected because it conflicts with the default full scan. |
| cardsift's own program file (the running `cardsift.exe`, whatever it's named) is always skipped and recorded as an exclusion | It contains the published test card numbers, so every scan reported it. Other copies of cardsift are still scanned. | Store the test numbers in a form the detector doesn't match, which would also quiet other copies — not chosen for now (owner decision: skip the program file). When `dotnet.exe` runs cardsift, nothing is skipped: that file isn't cardsift's. |

### 2.4 Windows file handling

| Situation | Behaviour | Reason |
|---|---|---|
| **Run as standard user** | Access-denied files are skipped silently: no per-file record, no count. The console says this is a limited scan. | A standard-user scan of `C:\` hits hundreds of thousands of access-denied files; listing them adds noise and no value. |
| **Run as administrator** | cardsift turns on Windows backup rights (`SeBackupPrivilege`) and opens files and folders with backup semantics, so files are read whatever their permissions. Read only: write access is never requested. The privilege is switched off again when the scan ends. If it can't be turned on, files are opened normally and access-denied files are reported as `not_scanned`. The `scan` record says which (`backup_rights`). | An administrator scan is meant to cover the whole disk; files with locked-down permissions are where sensitive exports end up. Backup rights don't get past locked files (`pagefile.sys`, registry files). |
| **Elevation** | cardsift never asks for elevation itself. The report's first record states the run mode. | The user chooses. |
| **Locked files** | Skipped immediately with no retry, each listed as `not_scanned` / `locked`. | Retrying slows a full scan for little gain. |
| **Junctions and symbolic links** | Not followed. | Avoids loops and double counting. `.lnk` shortcuts are ordinary files and are scanned. |
| **Unix domain sockets** (reparse tag `IO_REPARSE_TAG_AF_UNIX`, for example Intel's `ipfsrv.*` files) | `not_scanned` with reason `socket`. | A name programs connect to, with no contents; opening one fails, so the second full scan listed them as `read_error`. |
| **App execution aliases** (the `.exe` files in `%LOCALAPPDATA%\Microsoft\WindowsApps`, such as `winget.exe`) | Skipped and counted as links (`links_skipped`). | They point to installed apps and can't be opened as files: the first full scan listed 90 of them as `read_error`. Recognized by their reparse tag, read without opening the file's contents. |
| **Cloud-only placeholders** (OneDrive, Dropbox and similar) | Skipped, never downloaded. Already downloaded copies are scanned. | Scanning must not trigger downloads. Follow-up after phase 1. |
| **File size** | No limit. Files are read in ~1 MB chunks so memory use stays constant. | A size limit would hide large logs and database dumps, which are common places for card data. |
| **Long scans** | The console shows the file being scanned. | |
| **Last-accessed dates** | Not preserved. The Windows setting (`NtfsDisableLastAccessUpdate`, read from the registry without admin rights) is recorded in the `scan` record, and [known-gaps.md](known-gaps.md) says to make a forensic copy before scanning when dates matter. | Preserving the dates would mean opening every file with write-attributes access, which a read-only scanner shouldn't ask for and which fails on files the account can't write. On many PCs Windows turns these updates off anyway. |

### 2.5 Text encodings

Every file is read as raw bytes and searched as:

- ASCII / UTF-8 (digits and separators are single bytes in both), and
- UTF-16 little-endian and big-endian, at both byte alignments.

A finding records which encoding it was found in.

---

## 3. Output

### 3.1 Report file

- Format: **JSON Lines** (one JSON object per line), so a partial report is still readable and the file can be streamed.
- Location: `%USERPROFILE%\cardsift\reports\cardsift-YYYYMMDD-HHMMSS.jsonl`. A new file per scan; never overwritten.
- The folder is created if missing and is readable only by the current user.
- Profile root, not Documents, to avoid OneDrive syncing card data reports.
- No automatic deletion of old reports.

Record types:

| `type` | When | Main fields |
|---|---|---|
| `scan` | First line | tool version, start time, run mode (`standard_user` / `administrator`), targets, exclusions, background mode, `backup_rights`, `last_access_updates` (`enabled` / `disabled` / `unknown`) |
| `finding` | Each match | `level` (`high` / `low` / `test`, see Confidence levels in 2.1), `evidence` (every rule that applied, see below), `kind` (`pan` / `track1` / `track2`), `masked`, `brand`, `path`, `entry` (the path inside a ZIP file, only when the finding is in one, with the archive it's in in front for one inside a ZIP: `inner.zip > docs/a.csv`; a gzip file adds no name; in a PDF, `page 3` for page text or `object 12` for another stream, with the PDF's entry in front for a PDF inside an archive: `docs/a.pdf > page 3`), `line` **or** `offset` (from the start of the entry inside a ZIP, of the decompressed data of a gzip file, of a PDF page's rebuilt text or of a decoded PDF stream), `encoding`, and details of the file: `modified` (last-modified time), `size` (bytes), `owner` (account such as `CONTOSO\pat`, or its SID when the name can't be found); each is `null` when it can't be read |
| `not_scanned` | A file that could not be read or was skipped, or a ZIP entry that wasn't scanned | `path`, `entry` (only inside a ZIP or PDF, as for findings), `entries` (only for `unsupported_compression`, and `damaged` in a PDF: how many entries of that ZIP, or pages and streams of that PDF, `entry` being the first), `reason` (`locked`, `access_denied`, `container`, `cloud_only`, `disappeared`, `path_error`, `read_error`, `socket`, `redirected`; for ZIP, gzip and PDF files `encrypted`, `damaged`, `unsupported_compression`, `archive_too_large`) |
| `scan_error` | An unexpected error (usually a cardsift bug) | `path`, `error` (exception type only), `log` reference |
| `summary` | Last line | end time, status (`complete` / `incomplete` / `interrupted` / `failed`), counts (files and bytes scanned (for a ZIP or gzip file, the bytes its contents expanded to), `archives_opened` and `archive_entries_scanned` (ZIP and gzip files; a gzip file counts one file inside), `pdfs_opened` and `pdf_pages_scanned` (PDFs inside archives included), findings and `findings_by_level` (`high`, `low`, `test`), not scanned, containers, scan errors, links skipped, images, videos, audio and fonts skipped), seconds paused, `active_seconds` (start to finish less time paused; bytes scanned ÷ active seconds is the speed), whether the scan was limited |

A missing `summary` line means the scan was interrupted or crashed.

**Evidence:** each finding lists every confidence rule that applied, in this order: `test_number`, `binary`, `unusual_length` (12, 13 or 17–19 digits), `hyphenated_word`, `number_list`, `id_prefix` (after `:::` or a random seed call). The level follows from the list: `test` when it has `test_number`, `low` when it has anything else, `high` when it's empty. All rules are listed, not only the one that decided the level, so a test number found in binary data shows `["test_number", "binary"]` and a reviewer can filter on any rule. Considered: a single reason per finding — rejected because a low finding often has two (a 19-digit number after a hyphen) and a later rule change could then hide the other; free-text explanations — rejected because fixed names are easier to filter and count.

**Times** in the report are local time with the UTC offset, for example `2026-12-06T21:40:12-05:00` (owner decision): readers see their own clock time, and the offset keeps times from different PCs and daylight-saving changes unambiguous. The console shows local time without the offset.

**File details** are read only for files with findings (once per file), so they don't slow the scan. Owner names are looked up once per account and remembered, because a domain lookup can be slow. The last-accessed time is left out because the scan itself may change it (section 2.4), and the created time because copying a file resets it.

**Location:** `line` (1-based) for findings in text files; `offset` (byte offset) only for findings in binary data. Each finding has exactly one of the two.

### 3.2 Masking

| PAN length | Shown | Example |
|---|---|---|
| 15–19 digits | first 6 + last 4 | `411111******1111` |
| 12–14 digits | first digit + last 4 | `3*********5904` |

Track data findings show only the masked PAN, never the name, expiry, service code or discretionary data.

### 3.3 Deferred output features

Confidence levels came early (see 2.1): the first full scan showed findings were unusable without them. The `evidence` field (why a finding got its level) came after beta (see 3.1). Still deferred: more false-positive rules, designed with what beta scans show. Also deferred: unique-card counts (HMAC-SHA256 with a per-scan random key, because a plain hash of a PAN can be reversed by brute force), a detailed console view, CSV and HTML reports.

### 3.4 Exit codes

| Code | Meaning |
|---|---|
| 0 | Scan complete, nothing found |
| 1 | Card data found |
| 2 | Nothing found, but the scan was incomplete: unexpected errors (`scan_error`), or stopped with Ctrl+C. Skipped files (`not_scanned`) don't count. |
| 3 | Error: bad arguments, unsupported path, report could not be created |

### 3.5 Console

The start time when the scan begins. While it runs, one line shows the percentage done, the estimated time left and the file being scanned, for example `42% done, about 1 h 5 min left | C:\Users\...`. A short summary at the end: start and finish time and how long the scan took, whether it ran as administrator or as a limited scan (standard user), files and bytes scanned with the average speed while not paused, archives (ZIP and gzip files) opened and the files inside them scanned, findings, files skipped, containers, images, videos, audio and fonts not scanned, errors and the report path. Testers send this summary back (see [beta-testing.md](beta-testing.md)), so it holds what's needed to compare PCs. Never a full card number.

**Where card data was found** (owner decision): the count is followed by the count at each confidence level, for example `Card data found:  4 in 3 files (2 high confidence, 1 low, 1 test number)`. Below it, one line per file with findings: files with high-confidence findings first, then low, then files with only test numbers, in the order found within each level. Each line has the number of findings and the first masked number at the file's best level with its line (or byte offset for binary files), for example `C:\Users\pat\exports\orders.csv: 2 (first: 400012******9017, line 14)` or `C:\x.iso: 172 (low confidence, first: ...)`. At most 20 files, then "...and N more files: see the report". Each level keeps its own first 20 files, so thousands of test numbers found early can't push a real finding off the list. The console shows nothing that isn't already in the report: masked numbers (first 6 and last 4 digits at most, which PCI DSS allows to be displayed) and redacted paths. Console output can end up in terminal history or a scheduled task's log, which reveals where card data is; that is the same information as the report.

**Time left:** a second thread at below-normal priority walks the same targets and exclusions, listing folders only (no file is read), and adds up the size of the files the scan will read. Listing is much faster than reading, so the total is usually known early; until then the line says "estimating time left". Progress is the listed size of the files handled so far (scanned or skipped), and the time left assumes the average speed so far continues. No estimate is shown in the first 30 seconds, and the percentage stops at 99% because files can grow or appear after they were counted. Considered: the drive's used space as the total — rejected because it includes excluded, cloud-only and unreadable files, and doesn't work for folder targets.

**Pause:** P pauses the scan and P again resumes it; the line then says "Paused. Press P to resume, or Ctrl+C to stop." The scan stops at its next check: before each file, between 1 MB reads, and at each glyph of a PDF page, so a large file pauses within a second or so. While paused it holds at most one open file per scanning thread (opened with full sharing, so other programs can still use it) and the read buffers, which stay locked in RAM and out of crash dumps. The size count for the time-left estimate pauses too. Paused time is left out of the time-left estimate, shown in the summary ("took 2 h 5 min, paused 20 min") and recorded in the report (`paused_seconds`) and the log; the speed shown leaves it out. Ctrl+C works while paused. Keys are read only when both input and output are a console, so scheduled or redirected runs are unaffected. Considered: pausing only between files — rejected because one large file (a VM disk or a database) can take many minutes.

---

## 4. Errors and logs

| Error kind | Behaviour |
|---|---|
| Expected per-file errors (locked, access denied as admin, file disappeared, path problems, partial read) | `not_scanned` record; scan continues. |
| Unexpected per-file errors | `scan_error` record in the report, stack trace in the log, scan continues. |
| Fatal errors (bad arguments, path outside `C:\`, report can't be created, disk full) | Exit code 3. |
| Ctrl+C | Summary with status `interrupted`. |
| Crash | Best effort summary with status `failed`. |

One bad file never stops the scan. Only `scan_error` records make the scan incomplete. Files and folders skipped for an expected reason (`not_scanned`: locked, access denied, disappeared, cloud-only, path or read problems, containers, and encrypted, damaged or unreadable ZIP entries and gzip files) are listed and counted but don't.

Why: Windows always keeps some files locked (`pagefile.sys`, `hiberfil.sys`, registry files), and an administrator still can't open everything, so on a real full scan "any skipped file makes it incomplete" meant exit code 2 every time. Exit code 2 now points to something to fix (an unexpected error, see beta criterion 6). Considered: an exclusion list of known system files — rejected because it only covers the files we know about.

Logs go to `%USERPROFILE%\cardsift\logs\cardsift-YYYYMMDD-HHMMSS.log`, one per scan. **Every log line is passed through the detector and masked before it is written**, because .NET exception messages can include input values. No temporary files are created at all.

---

## 5. Handling card data in memory

| Rule | Detail | Status |
|---|---|---|
| 1. Avoid full PANs in `string`s | Strings are immutable and can't be cleared. Work on byte buffers and build only the masked form. | Guideline: a PR that puts a full PAN in a string must say so. |
| 2. One reusable read buffer per scanning thread | A pinned 1 MB buffer, reused; only the bytes just read are scanned. Never shared between threads. Several files are read at once, each by its own thread with its own buffer (see Scanning threads below). | Test: data from a previous file never shows up in the next file's findings. |
| 3. Clear buffers after use, even on errors | `finally` + `CryptographicOperations.ZeroMemory`, clearing only the used part; the whole buffer after a ZIP or gzip file or a failed read, because the decompressor can write more than a read reports, or write and then throw. The second buffer for an archive inside an archive is cleared whole and unlocked when done, also on errors and cancel. | Test forces a mid-file error; 10,000 damaged ZIPs, and 10,000 holding archives inside, each leave every buffer clear. |
| PDF decoders' work memory | The LZW decoder's table of strings is made of the decoded text. It's in 24 KB right after the read buffer, locked and kept out of crash dumps with it, and cleared when each stream is done. | Tests check it with the read buffer, also after 2,000 damaged streams. |
| 4. Candidate digits in stack memory | `stackalloc` buffers, zeroed in `finally`. | |
| Exception: ZIP, gzip and PDF decompression | Deflate keeps the last 32 KB it produced (its window) in native memory that isn't locked or cleared when freed. Accepted (owner decision, December 2026): for ordinary files, the Windows file cache already holds their plain contents; writing our own decompressor would add a large, risky piece of code. The decompressor is built into the single-file `cardsift.exe`, so nothing is unpacked to a temporary folder. |  AES decryption of PDFs uses Windows' own implementation (CNG), which keeps its copy of the key in its own memory; the decrypted data is written straight to cardsift's locked buffers. |

**System impact:** cardsift runs in Windows background mode by default (lower CPU, I/O and memory priority) so the computer stays usable during a full scan. `--fast` turns this off. Files are enumerated lazily and findings are streamed to the report, so memory stays flat. Files are opened with the sequential-scan hint.

**Scanning threads** (owner decision): several files are read at once, 2 in background mode and 4 with `--fast`; `--threads <n>` (1–16) overrides it. Opening a file is often slower than reading it, because antivirus checks each file as it's opened, so a scan that reads one file at a time mostly waits. Measured on the owner's laptop on files not yet in the Windows file cache (different slices of `C:\Windows\WinSxS` for each run): with `--fast`, one thread read about 95–155 files a second and four threads about 300–540 (3–4 times as many); in background mode, one thread read 85–215 and two threads 150–220 (about 1.7 times as many on average over four runs each). With files already cached, more threads also spread detection over several CPU cores. Each scanning thread has its own read buffer (rule 2), locked in RAM and kept out of crash dumps like before, so a scan locks a little over 1 MB per thread. One thread lists folders and writes the report and log; the scanning threads only read files and pass masked findings back, and the report comes out in the same order whatever the number of threads. A file's findings go to the report as they are found, once the scan reaches that file; until then a scanning thread holds at most 1,024 findings of a file and then waits, so a file with millions of card numbers can't fill memory. The console line shows the file whose results are being recorded; the files after it may already be read. Considered: reading ahead within one file with a second buffer — rejected because most of the time goes to opening files, not reading them (it would have saved about 10% in the same measurement); fewer threads on spinning disks — not done because the MVP only scans `C:\`, which is almost always an SSD now, and `--threads 1` remains for anyone who needs it. While a scan runs, Windows doesn't put the computer to sleep for being idle (`SetThreadExecutionState` with `ES_SYSTEM_REQUIRED`, released when the scan ends), so a long scan isn't cut short overnight. The screen can still turn off, and choosing Sleep or closing a laptop's lid still works; the scan carries on after the computer wakes. The log records whether Windows accepted the request. Considered: keeping the screen on too — rejected, it isn't needed and wastes power.

**Crash dumps** (added before beta, owner decision): if cardsift crashes, Windows Error Reporting may save the process memory to disk, including card numbers from the file being read. cardsift tells WER not to collect heap memory (`WerSetFlags` with `WER_FAULT_REPORTING_FLAG_NOHEAP`) and registers each 1 MB read buffer as excluded from dumps (`WerRegisterExcludedMemoryBlock`). Microsoft's documentation doesn't say whether an administrator-configured full dump (WER LocalDumps) honours both, so this reduces the risk rather than guaranteeing it. .NET's own crash dumps (`DOTNET_DbgEnableMiniDump=1`) are outside WER; cardsift logs a warning when that is set. The log records whether Windows accepted both settings. Considered: excluding cardsift from WER entirely (`WerAddExcludedApplication`) — rejected because it writes a permanent registry setting on the user's PC.

**Page file** (added before beta, owner decision): each read buffer, which holds raw file contents, is locked in RAM (`VirtualLock`, after raising the process's minimum working set by the buffer size; reading and raising the limit happen under one lock so scanners on several threads can't undercount, and unlocking lowers it again; each buffer is a page-aligned window in a slightly larger array, so two buffers never share a page and unlocking one can't unlock part of another), so Windows never writes it to `pagefile.sys`, where card data could stay on disk after cardsift exits. Standard users can do this; if Windows refuses, the scan runs as before and the log says so. Not covered: hibernation (`hiberfil.sys` saves all of RAM), the detector's small working buffers (a few KB around each match, cleared after use), and the Windows file cache, which holds the files cardsift reads like it does for any program.

---

## 6. Architecture

```
Cardsift.Cli        cardsift.exe: arguments, console, exit codes
   │
Cardsift.Scanning   Windows file walking, skip rules, buffers, background mode, report, log
   │
   ├── Cardsift.Pdf        PDF parser: objects, decryption, decoders, fonts, page text (no Windows APIs, no I/O)
   │
Cardsift.Detection  detection, validation, masking (no Windows APIs, no I/O)
```

- **Cardsift.Detection** is a reusable library with no Windows dependencies, so Linux support later is cheap and other programs can use it. Its public API returns only masked findings. Whether to publish it on NuGet will be decided later.
- **Cardsift.Pdf** is the PDF parser (see "PDF files" in 2.2), used only by Cardsift.Scanning, which gives it the locked memory it works in. It's a project of its own because it's the largest part of cardsift that reads untrusted input: without Windows code it can be fuzzed on Linux like the detector.
- **Cardsift.Scanning** owns everything that touches the file system.
- **Cardsift.Cli** is thin and uses only the public API of Cardsift.Scanning. A GUI in a later phase (WPF is an option) replaces only this project.
- Each project has its own test project.

### 6.1 Detector

A hand-written streaming state machine, not regular expressions (regex is used only as an independent reference in tests). Reasons: it must keep state across 1 MB chunk boundaries, search several encodings in one pass, avoid allocating strings for candidates, and stay fast on multi-gigabyte files.

```csharp
using var session = new DetectionSession();
var findings = new List<Finding>();
while ((n = stream.Read(buffer)) > 0) session.Feed(buffer.AsSpan(0, n), findings);
session.Complete(findings);
```

`Feed` and `Complete` add findings to the list as they become certain. `Reset` gets the session ready for the next file, so each scanning thread reuses one.

The session keeps a small carry-over window (the longest possible match) so a number split across two chunks is found once.

---

## 7. Verification and workflow

- AI writes the code; **the project owner reviews and approves every pull request**, after automated checks pass.
- Flow: branch → code and tests → push → pull request (what, why, how tested, risks) → checks → owner review → **owner merges**. AI never merges and never pushes to `main`.
- Tools: GitHub built-ins (Actions, CodeQL, Dependabot, dependency review, secret scanning with push protection, private vulnerability reporting, artifact attestations) and open-source test tools (xUnit, FsCheck, SharpFuzz, Stryker.NET, Coverlet, BenchmarkDotNet, .NET analyzers with warnings as errors).
- **Checks** (added once there was code): fast checks on every pull request (build and tests, including the card-data-leak test; CodeQL; dependency review) and slow checks nightly (fuzzing the detector and the PDF parser, mutation testing, opening an issue on failure). CodeQL runs without a build (`build-mode: none`) so generated code under `obj/` isn't reported as ours.
- No separate AI review of pull requests for now (owner decision); the owner reviews every PR.

### 7.1 Repository rules

Rules started out unnecessary with one maintainer, then were added once the checks existed:

| Ruleset | Rules | Why |
|---|---|---|
| `main` branch | Changes only through a pull request (0 approvals: the owner can't approve their own PRs, and only people with write access can merge); required checks *Build and test*, *Analyze C#*, *Dependency review*; branch up to date before merging; CodeQL blocks new high or critical security alerts and errors; review conversations resolved; squash merge only; no force-push or deletion. Admin bypass is for pull requests only, so nobody pushes straight to `main`. | Every commit on `main` passed the checks against the code before it; one commit per PR. |
| `release tags: create` | Only admins can create `v*` tags. | A tag starts a release. |
| `release tags: no move or delete` | Nobody can move or delete a `v*` tag; no bypass. | A version always points at the code it was built from. A failed release gets a new version number. |

Not used yet: signed commits (the AI's commits aren't signed yet) and `CODEOWNERS` (only one person can merge).

### 7.2 Test data

- Generated Luhn-valid numbers and published test card numbers may be used anywhere, including committed files.
- **Real card data from real systems never goes into the repository.**

### 7.3 Beta criteria

1. All automated tests pass, including chunk boundaries, UTF-8/UTF-16 equivalence, generated cases and fuzzing.
2. A test proves no full PAN reaches the report, console or logs.
3. A full `C:\` scan completes on the owner's PC and one other Windows 10/11 PC; results reviewed, false positives fixed or documented. Testers follow [beta-testing.md](beta-testing.md).
4. Speed measured and stated in the README.
5. README (install, usage, known gaps) and a checksummed or signed release on GitHub.
6. Real-world scans finish with every `scan_error` fixed or reclassified as expected.

Met on 2026-12-09 with `0.1.0-beta.3`. For criterion 3: full scans as administrator of the owner's PC (`0.1.0-beta.3`) and a beta tester's PC (`0.1.0-beta.2`), both with 0 scan errors; look-alikes rated high are in [look-alikes.md](look-alikes.md). Two high findings in the tester's Edge cache couldn't be checked, because the file exists only on that PC (owner decision: release without them).

---

## 8. Repository and releases

- Public from the start, Apache 2.0.
- Started with `README.md`, `LICENSE`, `SECURITY.md`, `.gitignore`, `.editorconfig`; `CONTRIBUTING.md` and `CODE_OF_CONDUCT.md` added in phase 1.
- Third-party runtime packages are allowed; a pull request adding one says which package, why, and who maintains it. Versions are locked with `packages.lock.json`.
- Semantic versioning: `0.1.0-beta.1` … `0.1.0` (MVP) → `0.2.0` … → `1.0.0`.
- Releases are built only by GitHub Actions from a tag. Each release has a single self-contained `cardsift.exe` (no installer; trimmed, so the parts of .NET it never calls are left out: about 13 MB instead of 74 MB; the release workflow scans a few test files with it, because the tests run untrimmed), `SHA256SUMS.txt`, a GitHub artifact attestation and release notes. Code signing through SignPath Foundation: the release workflow sends the exe to SignPath, which signs it after a person approves the request; once signing is on, a release is never published unsigned ([signing.md](signing.md)). Signing is off for now: SignPath Foundation turned down the first application (December 2026) for lack of public visibility, so releases are unsigned and Windows SmartScreen warns.
- **Name check** (2026-12-09; a quick search, not a legal clearance): the USPTO trademark search finds no live or dead mark for `cardsift`, `card sift` or names that sound like it, and a web search finds no product using the name. The closest marks are **SIFT** by Sift Science (registered, serial 88358059, class 42: fraud prevention for online payments), which is in the same field; **SIFT** and **SIFT WORKSTATION** (pending, class 9: digital forensic software, from Harbingers LLC and SANS's parent company); and **RED SIFT** (cybersecurity). Many software marks ending in -SIFT, from different owners, are registered side by side (STOCKSIFT, DEALSIFT, LINESIFT, TRUTHSIFT). Fine for an open-source tool; before registering the name or selling cardsift, have a trademark attorney do a full search, because Sift Science could object.

---

## 9. Later

| Item | When |
|---|---|
| Separate AI review of pull requests | Not planned for now |
| Signed commits required on `main` | Once the AI's commits are signed |
| Test data details | After code exists |
| Unseen test set: public files that cardsift was never tuned on, to measure false alarms and missed cards fairly, because the rules so far come from scans of the same few PCs. Split at random into a practice half (findings may be read to write rules) and a test half (only totals are read), with generated card numbers planted in copies of some files. The repository holds only download links, checksums and the script, not the files | Before more false-positive rules |
| More false-positive rules (levels and evidence are done) | After beta |
| Numbers that look like card numbers (IDs, barcodes, phone numbers, IBANs…): tests and context rules; see [look-alikes.md](look-alikes.md) | After beta |
| ZIP, DOCX, XLSX, gzip, and those inside one another | Done (see 2.2); a third level and other archive formats (7z, RAR, ...) later |
| PDF: composite fonts without a `/ToUnicode` map | Later (PDF reading, stage 3; PDFs inside archives, and LZW and ASCII85, are done, see 2.2) |
| EMV track 2 equivalent | v2 |
| Other drives, network drives | Later phase |
| Cloud-only file handling | Follow-up after phase 1 |
| GUI | Later phase |
| Linux | Later |
| NuGet package for `Cardsift.Detection` | Decide later |
| Aikido Safe Chain | Later |
| SignPath code signing | Workflow ready but off; SignPath Foundation turned down the first application, reapply once the project is better known ([signing.md](signing.md)) |
| USPTO trademark check for the name | Done 2026-12-09 (section 8); a full search by an attorney before registering the name |
