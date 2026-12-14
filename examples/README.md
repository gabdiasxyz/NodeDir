# NodeDir workflow examples

Each folder is a self-contained project with small, synthetic sample inputs. The `.ndir` starts with a comment explaining the scenario, input files, expected results, and any external tools it uses. Paths are relative to the project, so keep its sample files beside it.

Copy the **whole case folder** to a writable location before trying it. Run the copy so generated files do not end up alongside the repository's samples. Use a fresh copy if you want to reproduce the first run.

From the copied folder, replace `project.ndir` with the actual filename:

```powershell
nodedir is-valid .\project.ndir
nodedir run .\project.ndir
```

For projects that use **Run Tool**, install the listed programs and make sure their commands are on `PATH` in the terminal that starts NodeDir. Review the project's commands and any included scripts first, then run:

```powershell
nodedir run .\project.ndir --allow-run-tool
```

You can also open the `.ndir` in Desktop and inspect the graph before running it. Preview does not launch external programs; use Run to produce their actual outputs. Desktop preserves the introductory comment when you save.

## Workflows

See [Core node coverage](core-node-coverage.md) to find workflows that use a specific node.

### Simple

| Project | What it does |
| --- | --- |
| [Sort an inbox](simple/sort-inbox/) | Copies notes and spreadsheets into separate folders by extension. |
| [Redact handoff notes](simple/redact-handoff/) | Masks email addresses before writing a shareable text copy. |
| [Copy missing documents](simple/copy-missing-documents/) | Compares a master folder with a field kit and stages only missing documents, preserving subfolders. |
| [Format a clock correction](simple/format-reconciliation-offset/) | Turns a signed offset in minutes into a readable instruction for adjusting a clock. |

### Medium

| Project | What it does | External tools |
| --- | --- | --- |
| [Audit stock receipts](medium/audit-stock-receipts/) | Validates receipt JSON and totals accepted quantities. | — |
| [Group duplicate downloads](medium/group-duplicate-downloads/) | Groups downloads by content hash, even when filenames differ. | — |
| [Match invoices to orders](medium/match-invoices-to-orders/) | Joins invoices and orders by purchase order ID; separates matches, missing records, and ambiguous matches. | — |
| [Archive shift records](medium/archive-shift-records/) | Builds a `.tar.gz` from an explicit share list and leaves drafts out. | Built-in Windows `tar.exe` first on `PATH` |
| [Review incoming archives](medium/review-incoming-archives/) | Watches for new ZIP deliveries, extracts them, and publishes a review note. Optional cleanup and opening the note are off by default. | Windows; Notepad for optional review |
| [Prepare a catalog submission](medium/prepare-catalog-submission/) | Normalizes approved vendor records into a delivery folder and reports the originals that need review. | — |

### Complex

| Project | What it does | External tools |
| --- | --- | --- |
| [Design contact sheet](complex/design-contact-sheet/) | Makes uniform thumbnails, assembles a contact sheet, and hashes it. | ImageMagick 7 (`magick`) |
| [Create a lightweight video for review](complex/create-review-video/) | Makes a smaller MP4 and a poster image, then checks whether the video is wide enough for review. | FFmpeg with `libx264`; `ffprobe` with `-o` |
| [Approve commercial videos](complex/approve-commercial-videos/) | Transcribes submitted videos, copies only those that say every required word, and writes a CSV listing each decision and any missing words. | OpenAI Whisper CLI with the cached `tiny` model; FFmpeg |
| [Audio ingest](complex/audio-ingest/) | Normalizes the audio format for intake and totals durations from probe reports. | FFmpeg; `ffprobe` with `-o` |
| [PDF text handoff](complex/pdf-text-handoff/) | Extracts and cleans text from a work order PDF and checks for an approval marker. | Poppler `pdftotext` |
| [Package a release handoff](complex/release-handoff/) | Archives public changes with a JSON manifest while preserving relative paths. | — |
| [Reconcile stock records](complex/stock-reconciliation/) | Compares order and receipt files and checks the status of each match. A pending receipt intentionally returns exit code `1`. | Built-in Windows `findstr.exe` |
| [Plan inspection waves](complex/inspection-waves/) | Uses a counted loop and a reusable subnet to write a CSV of inspection ranges. | — |
| [Gate release assets](complex/release-asset-gate/) | Validates batches of JSON sidecars and reports which batches are rejected. The sample intentionally returns exit code `1`. | — |
