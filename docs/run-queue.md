# Run Queue

Use **Run Queue** to decide which file branch finishes first. Connect its **Files in** port to a file selection, then place it anywhere on that branch: for example, before or after **Sort**, or after **Copy** or **Rename** as the last node. Run Queue passes the file selection through without sorting or changing files.

**Queue Order** is an editable signed 32-bit integer (default `0`). It does not accept a wire: NodeDir plans the order before evaluating any nodes. For example, `-2` runs before `0`, and `0` before `10`. Canvas position and node creation order do not override a priority.

- A branch is a file connection path from its first node to its last. With an active queue, NodeDir runs each queued branch to completion before starting the next, then runs unmarked branches. Equal priorities and unmarked branches use the order of their last nodes in the saved project. With no active queues, existing execution order is unchanged.
- A marker before a split applies to every branch below the split. Shared upstream nodes run once. Multiple markers on one path may have the same order; conflicting orders or an invalid order on a connected marker stop the project before any file operation.
- A standalone marker has no scheduling effect and reports that it needs a file selection. It never falls back to browsing the default folder.

**Run**, **Run Preview**, and `dotnet run --project src/NodeDir.Cli -- run <.ndir path>` use the same schedule. Preview does not write files and still reports when it cannot predict an operation without running it.
