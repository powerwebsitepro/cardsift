# Beta testing cardsift

Thanks for testing cardsift on your computer. A full scan of `C:\` takes a few hours; the computer stays usable while it runs. This page explains how to run it and what to send back.

## What cardsift does and doesn't do

- It only reads files. It never changes, moves or deletes anything, and never sends anything over the network.
- Full card numbers are never written to the screen, the report or the logs. Findings are masked, for example `411111******1111`.
- The report does contain file paths and file owners, which can show user names, folder names and file names. You decide what to send back (see below).

## 1. Download

1. Download `cardsift.exe` and `SHA256SUMS.txt` from the [releases page](https://github.com/powerwebsitepro/cardsift/releases).
2. Check the download. In PowerShell, in the folder you saved it to:

   ```powershell
   (Get-FileHash .\cardsift.exe -Algorithm SHA256).Hash
   ```

   The result must match the number in `SHA256SUMS.txt` (upper or lower case doesn't matter).
3. cardsift isn't code-signed yet, so Windows SmartScreen may warn the first time you run it. Choose **More info** → **Run anyway**.

## 2. Run a full scan

1. Open PowerShell **as administrator** (right-click Windows PowerShell or Terminal → **Run as administrator**). As administrator, cardsift can read every file on `C:\`, read-only.
2. Go to the folder with `cardsift.exe` and run it:

   ```powershell
   .\cardsift.exe
   ```

3. Leave the window open. Keep using the computer as normal; cardsift runs at low priority. It keeps Windows from sleeping while idle, so you can leave it overnight; on a laptop, keep it plugged in and the lid open. If you need the disk for a while, press **P** to pause and **P** again to resume. **Ctrl+C** stops the scan early and still writes a summary.
4. At the end, cardsift prints a summary. Take a screenshot of it, or copy the text.

## 3. Collect the results

This command copies the parts of the report that matter for testing into one text file on your desktop: the scan settings, the summary, any scan errors and any files that couldn't be read. It leaves out the findings and the files skipped for expected reasons (locked, access denied, archives).

```powershell
$report = Get-ChildItem "$env:USERPROFILE\cardsift\reports\*.jsonl" | Sort-Object LastWriteTime | Select-Object -Last 1
Get-Content $report | Where-Object { $_ -match '^\{"type":"(scan|summary|scan_error)"|"reason":"read_error"' } | Set-Content "$env:USERPROFILE\Desktop\cardsift-beta-results.txt"
```

Open `cardsift-beta-results.txt` and read it before you send it. Scan errors and unreadable files include a file path; remove any you'd rather not share.

## 4. Send back

Please send:

1. `cardsift-beta-results.txt`.
2. The summary from the screen (screenshot or text).
3. A few facts about the computer:
   - Windows version (Settings → System → About).
   - Disk type: SSD or hard disk.
   - Used space on `C:\`.
4. How it went:
   - Did the computer stay responsive while cardsift ran?
   - Was the time estimate close?
   - Anything confusing or broken?

Optional, and only if you're comfortable: the masked numbers and paths of **high**-confidence findings, if you think some of them aren't card numbers. They help us fix false positives. The full report is in `%USERPROFILE%\cardsift\reports\`.

## 5. Clean up

cardsift doesn't install anything. Delete `cardsift.exe` and the `%USERPROFILE%\cardsift` folder (reports and logs) when you're done.
