# NodeDir CLI

Run saved `.ndir` workflows without the Desktop editor. From the repository root, use the .NET 10 SDK to package and install the CLI for your user:

```powershell
dotnet pack src/NodeDir.Cli -c Release -o artifacts/cli
dotnet tool install --global NodeDir.Cli --source ./artifacts/cli
```

Open a new terminal if `nodedir` is not found. On Windows, `%USERPROFILE%\.dotnet\tools` must be on `PATH`.

```powershell
nodedir --help
nodedir run "C:\projects\My Project.ndir"
nodedir debug "C:\projects\My Project.ndir"
```

`run` keeps its filesystem changes. `debug` uses the same Windows rollback journal as Desktop Debug Mode (256 MiB CLI limit) and must run in a non-administrator terminal. A successful one-shot debug run leaves its results in place for inspection until you press **Ctrl+C**. With Watch Folder, it processes arrivals until interrupted, then reverts the entire session. Run Tool, Open With, and other effects that cannot be reversed are blocked in Debug Mode.

A forced process kill cannot run rollback. If rollback reports a filesystem conflict, it stops without overwriting the conflicting file and leaves any retained originals in `.nodedir-debug-*` directories for manual recovery.

To remove the CLI, run `dotnet tool uninstall --global NodeDir.Cli`.
