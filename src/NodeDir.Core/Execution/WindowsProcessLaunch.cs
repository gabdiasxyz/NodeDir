namespace NodeDir.Core;

internal static class WindowsProcessLaunch
{
    // Hold during broad CreateProcess inheritance, or while explicit child handles are temporarily inheritable.
    internal static readonly Lock Gate = new();
}
