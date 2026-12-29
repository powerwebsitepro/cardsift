# Numbers that look like card numbers

Saved for a later phase (see "Later" in [design.md](design.md)). Nothing here is implemented yet beyond the rules already listed in design.md's Confidence levels. `tests/Cardsift.Detection.Tests/LookAlikeTests.cs` has a test for each row, with generated numbers in the context they were found in, so a rule change can't re-rate one without a test saying so.

A number only gets through if two filters let it:

1. **Prefix and length fall in a card range.** For example, Mastercard (51–55, 2221–2720) is 16 digits only, Amex (34, 37) is 15 only, Visa (4) is 13, 16 or 19, Diners (300–305, 36) is 14–19, UnionPay (62) and JCB (3528–3589) are 16–19. The full table is in `PanValidator`.
2. **Luhn check.** Random digits pass about 1 time in 10; IDs that use Luhn themselves always pass.

## Reported today

| Look-alike | Length | Prefix that matches | Luhn | Rated |
|---|---|---|---|---|
| South African ID number | 13 | `4` (born in the 1940s), Visa-13 | Always (it uses Luhn) | low (13 digits) |
| EAN-13 barcodes (Germany 400–440, Japan 45/49, Russia 46…) | 13 | `4`, Visa-13 | ~10% | low |
| German phone numbers in international form (`49 15x…`) | 13 | `49`, Visa-13 | ~10% | low |
| Brazilian company ID (CNPJ), digits only | 14 | `300–305`, `36` (Diners) | ~10% | **high** |
| GTIN-14 case codes with indicator 3 (`30x…`) | 14 | Diners 300–305 | ~10% | **high** |
| French IBANs printed in groups (`FR76 3000 6000 0112 3456 7890 189`) | 16 in groups of 4 | `3000…`, Diners | ~10% | low with the list rule (PR #38), high without it |
| Chinese resident ID (Gansu `62…`, Jiangxi `36…`) | 18 | UnionPay 62, Diners 36 | ~10% | low (18 digits) |
| 64-bit IDs or hashes printed as decimals, such as the `FormSign` values in Edge's `Autofill\...\v1FieldTypes.json` (the same 40 on every PC) | 19 | `4` (Visa-19), `62`, `36`, `3528–3589` | ~10% | low (19 digits) |
| Random 16-digit database IDs, order and account numbers | 16 | `4`, `51–55`, `62`, `65`… | ~10% | **high** |
| US bank account numbers (8–17 digits) | 16 | any card prefix | ~10% | **high** |
| Mobile subscriber IDs (IMSI) with Caribbean country codes 34x/37x | 15 | Amex 34/37 | ~10% | **high** (rare) |
| Network tokens (Apple Pay and Google Pay device numbers) | 16–19 | real card ranges | Always | high: indistinguishable from real cards by design |
| Merchant IDs that are 16 digits starting 51–55, or 15 digits starting 34/37 | 16 / 15 | Mastercard / Amex | ~10% | **high**; no processor known to issue these |
| ACH trace numbers from thrift institutions (routing prefix 30) | 15 | Diners 300–305 | ~10% | **high** |

### Seen in a full scan (December 2026)

Rated **high** after full `C:\` scans of the owner's PC and a beta tester's PC, another of the owner's PC with 0.2.0-beta.1 (which opens ZIP and gzip files, such as compressed browser cache entries), and a second beta tester's PC with 0.1.0 (the last six rows, checked against the public copies of those files); everything else rated high on the owner's PC was the owner's own test data. The last column says how they are rated now.

| Look-alike | Where | Context | Rated now |
|---|---|---|---|
| Sentry project IDs (16 digits) | Adobe Acrobat web resources (`dc-sdk-*-manifest.js` and others); the same number on both PCs | the path of an error-reporting URL: `https://<key>@o<org>.ingest.sentry.io/<project>` | high |
| Social media video IDs (16 digits) | Firefox cache (a search results page) | the last part of a video link: `https://www.facebook.com/<page>/videos/<title>/<16 digits>/` | high |
| 64-bit registry values written as decimals (16 digits) | Windows Update downloads (`SoftwareDistribution\Download\...\*.manifest`), for example Windows Security's `GracePeriodStates`; the same number on both PCs | `<registryValue name="..." valueType="REG_QWORD" value="<16 digits>" />` | high |
| 64-bit hex IDs that happen to have no letters (16 digits) | Windows diagnostics settings (`ProgramData\Microsoft\Diagnosis\DownloadedSettings\utc.allow.json` and `.bk`); the same number on both PCs | JSON patch entries `{"op":"add","path":"/settings/UTCAllow:::<16 hex digits>","value":2}`: the file lists tens of thousands of these IDs, so a few are all 0–9 and pass Luhn | low (after `:::`) |
| Random number seeds (15–16 digits) | SciPy source and tests | `np.random.default_rng(<seed>)` | low (seed call) |
| PostgreSQL object IDs in groups of four | `postgres.bki` (PostgreSQL and Anaconda) | catalog rows such as `insert ( 1234 ... 1234 1234 1234 1234 - - ... )`: four 4-digit IDs in a row with single-digit fields around them, so the list rule doesn't apply | high |
| Pipe-separated values | Edge cache (a Bing page) | `u="12\|1234\|<16 digits>\|<letters>"`: kept high on purpose, because card numbers in pipe-separated exports look the same | high |
| Amazon ad and campaign IDs (15 digits starting `300`/`301`, Diners) and tracking IDs (16 digits) | Chrome cache (Amazon product and search pages); 36 numbers in 7 files on the owner's PC | JSON in the page: `"adId":"<15 digits>"`, `"campaignId":"<15 digits>"`, an ASIN and ID pair `B0FJY1M561:<15 digits>`, and tracking URLs `log-action.html?qualifier=…&id=<16 digits>&…&adId=<15 digits>` | high |
| Mail server message IDs (14 digits, Diners or Maestro) | An email delivery log exported to CSV and opened from Outlook (`Olk\Attachments`) | the server's reply in each row: `250 2.6.0 <…@…> [InternalId=<14 digits>, Hostname=…]` | high |
| 16-character hex hashes that happen to have no letters (16 digits) | Microsoft Teams cache (a JavaScript file); the same number in 3 cache files | a map of chunk numbers to hashes: `299410:"3d0f28d840e43f27",299423:"<16 digits>",…` | high |
| Unicode code points in groups of four | MySQL's `charsets\keybcs2.xml` (Anaconda) | a table of 4-digit hex code points: `2261 00B1 <four groups with no letters> 00F7 …`; the groups next to them have letters, so the list rule doesn't apply | high |
| Large numbers in math library tests (16 digits) | SymPy tests (Anaconda): `polys\tests\test_rings.py`, `physics\biomechanics\tests\test_curve.py` | polynomial coefficients `<digits>*t**16 + …` and mpmath mantissas `mpmath.mpf((0, <16 digits>, -54, 53))` | high |
| Operands and results in Python's decimal tests (16 digits) | CPython's decimal test data (`add`, `ddAdd`, `fma`, `ddFMA`, `ddDivide` and `ddShift.decTest`); 28 findings in 6 files | test lines such as `ddadd7540 add '<16 digits>' 0.499999999 -> '<16 digits>' Inexact Rounded` and `dddiv4041 divide <16 digits> <16 digits> -> 1.000000000002632` | high |
| Decimal64 encodings in hex that happen to have no letters (16 digits, `2238…`) | the same test data (`ddEncode` and `ddCanonical.decTest`); 9 findings | the encoded value after `#`: `decd409 apply 0 -> #2238000000000000` | high |
| Chrome Status feature IDs (16 digits) | the `chrome-devtools-mcp` npm package's bundled JavaScript | `{chromeStatusFeature:<16 digits>,milestone:92}` and links `https://chromestatus.com/feature/<16 digits>` | high |
| A webcam model number (16 digits, UnionPay `62`) | Nmap's `nmap-os-db` | a comment naming the device: `# Panasonic BB-HCM381 Model <16 digits> Firmware(Boot) 1.32 …` | high |
| An example argument (15 digits, Amex `34`) | MySQL's `sys` schema, `format_time.sql` | the usage example in a comment: `mysql> select format_time(<15 digits>);` | high |
| Made-up numbers for brands not in the published test lists (Mir `2200…`, Discover `6450…`, Troy `9792…`) | zod's tests (`credit-card.test.ts`) | a table of brand and number: `["Mir", "<16 digits>"],` | high |
| Glyph numbers and widths in a PDF font's width table (16 digits in groups of four) | PDF files with embedded fonts; the same number in five unrelated PDFs on the owner's PC | four numbers between two arrays: `/W[… [250 333]<four groups>[600] …]` | low (PDF array) |
| Marked-content numbers in a PDF's page structure (16 digits in groups of four) | tagged PDF files, such as product manuals | `/K[<four numbers in a row>]` | low (PDF array) |
| Object numbers and positions in a PDF object stream (14 digits in groups of 4-6-4, Diners) | large PDF files (3,000 objects or more) | the table at the start of the stream: `3055 104200 3056 104377 …` | low (compressed object streams; the test is in `PdfTests.cs`) |

## Already rejected

- **15-digit merchant IDs starting 518**: wrong length for Mastercard (16 only). Merchant IDs are 15 characters because of ISO 8583 field 42 (card acceptor ID); terminal IDs (field 41) are 8.
- **IMEI** (15 digits, Luhn): prefixes 35, 86, 01, 99; the only 15-digit range is Amex 34/37.
- **SIM card number (ICCID)** (19–20 digits, starts 89, Luhn): 89 isn't a card range.
- **ACH trace numbers** (15 digits): start with a routing-number prefix (00–12, 21–32…), never 34 or 37 (Amex). Except those starting 300–305: Diners Club takes 15 digits, so they are reported (see the table above).
- **Timestamps**: Unix ms/µs/ns start with 17; .NET ticks (`639…`) and Windows file times (`134…`) aren't card ranges.
- **Fuel, fleet, healthcare and private-label gift cards**: ISO industry digits 7 and 8, and most of 60xx and 63xx, are outside the table.
- **USPS tracking numbers** (20–22 digits) and **dispute reference numbers (ARN)** (23 digits): too long; a longer run of digits is never split.
- **Compact IBANs** (`FR7630006…`): joined to letters.
- **Amazon order numbers**: grouped 3-7-7, not a card grouping.
- **Italian VAT and certificate IDs** (`VATIT-…`): rated low by the hyphen rule.

## Need real samples to judge

Visa transaction IDs (15 digits), Amex and Discover network reference IDs (15 digits), and store gift cards in the UnionPay or Discover ranges. Masked examples (first 6 and last 4 digits) would settle their prefixes.

Two numbers rated high in a beta tester's Edge cache weren't checked: the file exists only on that PC, and Edge may have cleared it since. Other numbers found in browser caches were IDs in links or page data (see above).

## Ideas for that phase

- The rows still rated **high** (14-digit CNPJ and GTIN-14, random 16-digit IDs, bank account numbers) have no pattern that separates them from real cards. Options are context words near the number (`CNPJ`, `GTIN`, `account`), which design.md lists under "More false-positive rules: After beta".
