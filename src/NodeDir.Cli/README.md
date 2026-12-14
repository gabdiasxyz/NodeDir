# NodeDir CLI

Run saved `.ndir` workflows without the Desktop editor. From the repository root, use the .NET 10 SDK to package and install the CLI for your user:

```powershell
dotnet pack src/NodeDir.Cli -c Release -o artifacts/cli
dotnet tool install --global NodeDir.Cli --source ./artifacts/cli
```

Open a new terminal if `nodedir` is not found. On Windows, `%USERPROFILE%\.dotnet\tools` must be on `PATH`.

To verify the installation and see how to use the CLI, run `nodedir --help`.

To remove the CLI, run `dotnet tool uninstall --global NodeDir.Cli`.

### Editing projects with MCP

Configure an MCP client to launch `nodedir` with the arguments `mcp`, `start`, `--workspace`, and the absolute path to your project directory. The client starts the server in the foreground and communicates over stdio; no TCP port or Desktop process is required. Workspace access requires a fixed local Windows NTFS volume. Give the client a workspace containing only the projects it should edit.

```powershell
nodedir mcp status --workspace "C:\Workflows"
nodedir mcp reload --workspace "C:\Workflows"
nodedir mcp stop --workspace "C:\Workflows"
```

Without `--workspace`, these commands use the current directory. `reload` rechecks the workspace without restarting the session; project reads always come directly from disk. If revalidation fails, the command reports the reason on stderr. The active client's stdio remains reserved for MCP messages. `stop` requests a cooperative exit. A client configured to reconnect may launch it again.

- `list_nodes` lists built-in node registry entries, default settings, and ports. Pass `{"kind":"build-string"}` to get just that exact kind in the same `nodes` array. The catalog describes defaults, not the full saved shape.
- `describe_node` takes an exact kind (for example `{"kind":"build-string"}` or `{"kind":"subnet"}`). It returns detailed behavior, a concrete use example, whether the node has effects, and settings and ports with saved IDs and types. Look for `required`, `defaultValue`, `connectable`, and `choiceValues` (the actual saved strings, which can differ from the displayed `choices`). It also describes any dynamic inputs, typed boundary, setting-driven port variants, or inferred types.
- `describe_project_format` documents the current `.ndir` envelope, zero-based wires, setting and port IDs, dynamic inputs, typed boundaries, promotions, and loop trios.
- `list_examples` lists project IDs and summaries. It includes one `node:<kind>` for each registry entry and `node:subnet`, one `template:<id>` for every shipped palette template. Filter with `{"category":"node"}`, `{"category":"template"}`, or an exact `{"kind":"copy"}` / `{"kind":"template:filter-by-text"}`.
- `get_example` takes an exact ID (for example `{"id":"node:copy"}`) and returns the complete, structurally validated `.ndir` as `json`. Pass that string directly to `validate_project` or `write_project`. Neither example tool reads workspace files or runs the project. Template examples retain the shipped child graph and add concrete saved operands, typed input/output wires, and `usage` with sample setup, expected output, warnings, and a description of the shipped child graph. Follow that setup next to the saved example; use disposable inputs and only run explicitly after reviewing the file and any required Windows tools or consent flags.
- `describe_node` also accepts a palette ID such as `{"kind":"template:filter-by-text"}`. This returns the shipped wrapper's promoted settings and typed boundary ports. Save `kind: "subnet"` and the bare `templateId` (for example `"filter-by-text"`), not the palette ID, and keep the `network`. Inside the subnet use `port` on boundary cards; on the wrapper use each child boundary's `port.id`.

- `read_project` returns the complete `.ndir` JSON and its revision. Project paths are workspace-relative.
- `validate_project` validates a complete `.ndir` document without running it.
- `write_project` takes complete `.ndir` JSON. Omit `expectedRevision` only to create a file. To edit an existing project, pass the revision from `read_project`; on conflict, reread and reconcile before retrying. Revision checks coordinate NodeDir writers; avoid simultaneous saves in unrelated editors that do not share that lock. Do not use MCP or `nodedir project write` to replace files whose custom NTFS audit rules must be retained; workspace writes do not preserve those rules.

For an Input, an applicable CLI override takes precedence over a containing wire, then an enabled local default, then the promoted wrapper fallback. When enabled, a wired Default Value takes precedence over the saved literal. Keep required saved setting keys even when wired. `from` and `to` refer to saved array order, not evaluation order; dependencies and Run Queue govern execution. Preserve file-row provenance when carrying per-file values through filters or reordering. Structure validation does not read workflow operands, and Preview may defer effects or show samples rather than Run results.

Use `nodedir project --help` for the same read/validate/write operations without an MCP client. `project validate` and `project write` read UTF-8 JSON on stdin. Editing does not run a workflow; execute it explicitly with `nodedir run`. In the Desktop editor, use **Project → Reload Project** to load changes from disk in the current tab. Reload does not run the project or discard unsaved edits.

Raw authoring writes UTF-8 without a byte-order mark (BOM). Reading a UTF-8 BOM file omits the BOM from the returned JSON text, but the revision covers the actual saved bytes. Saving that JSON back can therefore change the revision even without a JSON edit. Use the revision returned by the write for subsequent edits.

CLI/MCP authoring limits the UTF-8 JSON to 16 MiB (16,777,216 bytes), including any alias but excluding an optional UTF-8 BOM on input. Read revisions still hash the original file bytes, including the BOM; new writes omit the BOM and are limited to 16 MiB after preserving any alias. Existing larger projects can still be opened or reloaded in Desktop, and inspected or run in the CLI by path or registered alias. To save a larger project again, reduce it to 16 MiB or less, or split it into smaller projects. A save over the limit leaves the existing file unchanged.

#### Authoring a subnet

Save a node with `kind: "subnet"`, a nonblank `name`, a `parameters` object, and a `network` containing its own `nodes` and `links`. Child Input and Output cards define the wrapper's external ports via their `port.id` values. Inside the child graph, wire those cards using the literal port ID `port`. For a promoted scalar Input, put the field definition in the child's `port.parameter` (its `id` and `type` must match `port`) and the saved value under that ID in the wrapper's `parameters`. Use `{}` for the wrapper's `parameters` if nothing is promoted.

Retrieve `node:subnet` through `get_example` to see how a promoted String is used inside a subnet. The MCP example data lives in `examples-mcp/nodes.json` and `examples-mcp/templates.json`.

### Expressions in saved workflows

- In a text template, `result-{##}-$(if([InputA] > 0, 'ok', 'skip'))` combines an outer numbering mask with a native NCalc expression. Inside `$()`, write `[ParameterName]` for a typed input and `[Row Index]` for the zero-based row number. Use `+` for text concatenation and `$$(...)` for literal `$(...)` text in a template.
- In Compare, enter a Boolean condition such as `InputA >= 1 and InputA < 10`. In Split, refer to an upstream file attribute as `[System.FileExtension]` and use a native condition such as `[System.FileExtension] in ('.jpg', '.png')`. Missing attribute values go to Unmatched. For regular expressions, connect a Regex Match Boolean output to Split instead.

In an authored expression, a node parameter takes precedence over an attached attribute of the same name. For example, attach `Label` with Set Attribute, then use `$([Label])-$0` in Rename's replacement. Only the current file occurrence supplies attributes: NodeDir never reads properties implicitly or chooses a file for a scalar expression. In Compare, the referenced inputs must supply a per-file row; if they supply rows from different files at the same position, use the typed inputs alone or align the file selections before looking up an attribute. Regex Replace evaluates replacement expressions only when the regex matches.

Literal paths and wired text are not evaluated as expressions. NodeDir does not translate older custom operators or masks inside `$()`. NCalc's `+` uses its own text conversion rules; to use NodeDir's template formatting for a number, interpolate the calculation separately (for example, `amount-$(1.25 + 0.25).txt` produces `amount-1.5.txt`).

The CLI accepts only current `.ndir` documents: `version: 4` with an explicit Boolean `subnetExport` (`false` for an ordinary project, `true` for a standalone subnet export). Older project formats and String wires into Split's condition field are not supported.
