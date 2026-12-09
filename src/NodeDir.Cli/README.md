# NodeDir CLI

Run saved `.ndir` workflows without the Desktop editor. From the repository root, use the .NET 10 SDK to package and install the CLI for your user:

```powershell
dotnet pack src/NodeDir.Cli -c Release -o artifacts/cli
dotnet tool install --global NodeDir.Cli --source ./artifacts/cli
```

Open a new terminal if `nodedir` is not found. On Windows, `%USERPROFILE%\.dotnet\tools` must be on `PATH`.

To verify the installation and see how to use the CLI, run `nodedir --help`.

To remove the CLI, run `dotnet tool uninstall --global NodeDir.Cli`.
