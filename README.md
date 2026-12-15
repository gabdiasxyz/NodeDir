<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/readme/header-dark.png">
    <img src="docs/readme/header-light.png" width="480" height="120" alt="NodeDir: Visual file automation for Windows">
  </picture>
</h1>

<p align="center">
  <a href="https://github.com/gabdiasxyz/NodeDir/releases/download/v1.0.088/NodeDir-Setup-x64.exe"><img src="https://img.shields.io/badge/Download-Windows%20x64-0078D4?logo=windows&amp;logoColor=white" alt="Download Windows x64 installer"></a>
  <a href="https://github.com/gabdiasxyz/NodeDir/releases/tag/v1.0.088"><img src="https://img.shields.io/badge/Release-1.0.088-555" alt="Release 1.0.088"></a>
</p>

<p align="center">
  <a href="https://learn.microsoft.com/dotnet/csharp/"><img src="https://img.shields.io/badge/C%23-239120" alt="C#"></a>
  <a href="https://dotnet.microsoft.com/download/dotnet/10.0"><img src="https://img.shields.io/badge/.NET%2010-512BD4" alt=".NET 10"></a>
  <a href="https://learn.microsoft.com/dotnet/desktop/wpf/"><img src="https://img.shields.io/badge/WPF-0078D4" alt="WPF"></a>
  <a href="https://github.com/miroiu/nodify"><img src="https://img.shields.io/badge/Nodify-4C1" alt="Nodify"></a>
</p>

- [About NodeDir](#about-nodedir)
- [Documentation](#documentation)
- [Installation](#installation)
  - [Windows x64 installer](#windows-x64-installer)
  - [Build from source](#build-from-source)
- [Running NodeDir](#running-nodedir)
- [Interfaces](#interfaces)
  - [Desktop](#desktop)
  - [Command line](#command-line)
  - [MCP](#mcp)
- [Examples](#examples)
- [License](#license)

## About NodeDir

NodeDir automates repetitive work with files. Connect nodes to build a workflow, save it as a `.ndir` project, and reuse it with new inputs instead of repeating the steps by hand.

The Windows Desktop editor and the CLI share the same C#/.NET workflow engine. Build and preview workflows visually, run them from a terminal, process files as they arrive, and use the CLI to schedule workflows to run when you sign in to Windows.

![NodeDir Desktop previewing an inbox sort, then reporting four copied files](docs/readme/node-dir-desktop.gif)

## Documentation

In the Desktop editor, open **Help → Documentation**. The offline manual covers core nodes, CLI commands, expression syntax, and program internals. Node pages include walkthroughs and downloadable projects.

For terminal and MCP usage, see the [CLI guide](src/NodeDir.Cli/README.md). For complete workflows with sample inputs, see the [examples catalog](examples/README.md).

## Installation

**Windows x64 only.** This release was tested on Windows 11 Pro, version 23H2 (build 22631). Other Windows versions and architectures have not been verified. Linux and macOS are not supported.

### Windows x64 installer

Download and run [`NodeDir-Setup-x64.exe`](https://github.com/gabdiasxyz/NodeDir/releases/download/v1.0.088/NodeDir-Setup-x64.exe). Setup installs for the current user and includes the .NET runtime.

| Setup selection | Installs |
| --- | --- |
| Default | Desktop editor, CLI, and MCP server |
| **Install Only CLI** | CLI and MCP server, without the editor |

After installation, open a new terminal and run `nodedir --help`. If you previously installed the CLI as a .NET tool, use `Get-Command nodedir -All` in PowerShell to check which executable your terminal is using.

### Build from source

On Windows with the **.NET 10 SDK**, run the following from the repository root:

```powershell
dotnet build NodeDir.slnx -c Release
dotnet run --project src/NodeDir.Desktop -c Release
```

To launch the CLI from source, use `dotnet run --project src/NodeDir.Cli -c Release -- --help`.

## Running NodeDir

Start with [Sort an inbox](examples/simple/sort-inbox/). Copy the whole example folder to a writable location so its sample inputs stay next to the project. The workflow copies notes and spreadsheets into separate folders by extension and leaves the originals in place.

- **Desktop:** Open `sort-inbox.ndir`, inspect the graph and its preview, then click **Run** to create the copies.
- **CLI:** Open a terminal in the copied example folder and run:

  ```powershell
  nodedir is-valid .\sort-inbox.ndir
  nodedir run .\sort-inbox.ndir
  ```

## Interfaces

### Desktop

Use the visual editor to connect typed nodes, group reusable steps into subnets, and inspect planned changes without writing files. Use **Run** to apply changes or **Watch Folder** to trigger a workflow when files arrive.

### Command line

Run saved workflows without opening the editor. The CLI also supports parameter overrides, project validation, debugging, and Windows startup scheduling. Run `nodedir --help` for the command list.

### MCP

An MCP client can discover nodes and templates and create, validate, or edit `.ndir` projects without the Desktop editor. Configure the client to start `nodedir` with these arguments: `mcp`, `start`, `--workspace`, and the absolute path to a project folder on a local Windows NTFS volume. The server uses stdio. Editing a project does not execute it; run it explicitly with `nodedir run`.

## Examples

This table lists the ready-to-run workflows in [`examples/`](examples/README.md). Each folder includes a `.ndir` project and any sample inputs it needs. Copy the whole folder to a writable location before running it.

The [MCP authoring examples](src/NodeDir.Cli/examples-mcp/) are a separate collection of node and template examples.

| Workflow | What it does | External tools |
| --- | --- | --- |
| [Sort an inbox](examples/simple/sort-inbox/) | Copies notes and spreadsheets into separate folders by extension. | — |
| [Redact handoff notes](examples/simple/redact-handoff/) | Masks email addresses before writing a shareable text copy. | — |
| [Copy missing documents](examples/simple/copy-missing-documents/) | Compares a master folder with a field kit and stages only missing documents, preserving subfolders. | — |
| [Format a clock correction](examples/simple/format-reconciliation-offset/) | Turns a signed offset in minutes into a readable instruction for adjusting a clock. | — |
| [Audit stock receipts](examples/medium/audit-stock-receipts/) | Validates receipt JSON and totals accepted quantities. | — |
| [Group duplicate downloads](examples/medium/group-duplicate-downloads/) | Groups downloads by content hash, even when filenames differ. | — |
| [Match invoices to orders](examples/medium/match-invoices-to-orders/) | Joins invoices and orders by purchase order ID; separates matches, missing records, and ambiguous matches. | — |
| [Archive shift records](examples/medium/archive-shift-records/) | Builds a `.tar.gz` from an explicit share list and leaves drafts out. | Built-in Windows `tar.exe` first on `PATH` |
| [Review incoming archives](examples/medium/review-incoming-archives/) | Watches for new ZIP deliveries, extracts them, and publishes a review note. Optional cleanup and opening the note are off by default. | Windows; Notepad for optional review |
| [Prepare a catalog submission](examples/medium/prepare-catalog-submission/) | Normalizes approved vendor records into a delivery folder and reports the originals that need review. | — |
| [Design contact sheet](examples/complex/design-contact-sheet/) | Makes uniform thumbnails, assembles a contact sheet, and hashes it. | ImageMagick 7 (`magick`) |
| [Create a lightweight video for review](examples/complex/create-review-video/) | Makes a smaller MP4 and a poster image, then checks whether the video is wide enough for review. | FFmpeg with `libx264`; `ffprobe` with `-o` |
| [Approve commercial videos](examples/complex/approve-commercial-videos/) | Transcribes submitted videos, copies only those that say every required word, and writes a CSV listing each decision and any missing words. | OpenAI Whisper CLI with the cached `tiny` model; FFmpeg |
| [Audio ingest](examples/complex/audio-ingest/) | Normalizes the audio format for intake and totals durations from probe reports. | FFmpeg; `ffprobe` with `-o` |
| [PDF text handoff](examples/complex/pdf-text-handoff/) | Extracts and cleans text from a work order PDF and checks for an approval marker. | Poppler `pdftotext` |
| [Package a release handoff](examples/complex/release-handoff/) | Archives public changes with a JSON manifest while preserving relative paths. | — |
| [Reconcile stock records](examples/complex/stock-reconciliation/) | Compares order and receipt files and checks the status of each match. A pending receipt intentionally returns exit code `1`. | Built-in Windows `findstr.exe` |
| [Plan inspection waves](examples/complex/inspection-waves/) | Uses a counted loop and a reusable subnet to write a CSV of inspection ranges. | — |
| [Gate release assets](examples/complex/release-asset-gate/) | Validates batches of JSON sidecars and reports which batches are rejected. The sample intentionally returns exit code `1`. | — |

Install any listed tools separately. See the [example setup guide](examples/README.md) for instructions and [core node coverage](examples/core-node-coverage.md) to find workflows that use a specific node.

## License

NodeDir's own code and documentation are available under the [MIT License](LICENSE). Third-party components remain under their respective terms; see the [shared dependency notices](src/ThirdPartyNotices/) and [CLI dependency notices](src/NodeDir.Cli/licenses/).
