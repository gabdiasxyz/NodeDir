# NodeDir CLI

Run saved `.ndir` workflows without the Desktop editor. From the repository root, use the .NET 10 SDK to package and install the CLI for your user:

```powershell
dotnet pack src/NodeDir.Cli -c Release -o artifacts/cli
dotnet tool install --global NodeDir.Cli --source ./artifacts/cli
```

Open a new terminal if `nodedir` is not found. On Windows, `%USERPROFILE%\.dotnet\tools` must be on `PATH`.

To verify the installation and see how to use the CLI, run `nodedir --help`.

To remove the CLI, run `dotnet tool uninstall --global NodeDir.Cli`.

### Expressions in saved workflows

- In a text template, `result-{##}-$(if([InputA] > 0, 'ok', 'skip'))` combines an outer numbering mask with a native NCalc expression. Inside `$()`, write `[ParameterName]` for a typed input and `[Row Index]` for the zero-based row number. Use `+` for text concatenation and `$$(...)` for literal `$(...)` text in a template.
- In Compare, enter a Boolean condition such as `InputA >= 1 and InputA < 10`. In Split, refer to an upstream file attribute as `[System.FileExtension]` and use a native condition such as `[System.FileExtension] in ('.jpg', '.png')`. Missing attribute values go to Unmatched. For regular expressions, connect a Regex Match Boolean output to Split instead.

Literal paths and wired text are not evaluated as expressions. NodeDir does not translate older custom operators or masks inside `$()`. NCalc's `+` uses its own text conversion rules; to use NodeDir's template formatting for a number, interpolate the calculation separately (for example, `amount-$(1.25 + 0.25).txt` produces `amount-1.5.txt`).

The CLI accepts only current `.ndir` documents: `version: 4` with an explicit Boolean `subnetExport` (`false` for an ordinary project, `true` for a standalone subnet export). Older project formats and String wires into Split's condition field are not supported.
