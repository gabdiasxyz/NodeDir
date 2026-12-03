using System.Runtime.InteropServices;

// Ctrl+C/Break are handled by Console.CancelKeyPress. Terminal closure uses a different signal.
internal sealed class ConsoleShutdown : IDisposable
{
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConsoleHandler? _windows;
    private readonly PosixSignalRegistration? _hangup;

    public ConsoleShutdown(CancellationTokenSource cancellation)
    {
        if (OperatingSystem.IsWindows())
        {
            _windows = controlEvent =>
            {
                const uint closeEvent = 2;
                if (controlEvent != closeEvent)
                    return false;
                cancellation.Cancel();
                // Windows gives a closing console only a short grace period; cleanup is best effort.
                _finished.Task.Wait(TimeSpan.FromSeconds(4));
                return true;
            };
            if (!SetConsoleCtrlHandler(_windows, true))
                _windows = null; // A process started without a console can still receive Ctrl+C or be cancelled externally.
        }
        else
        {
            _hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
            {
                context.Cancel = true;
                cancellation.Cancel();
            });
        }
    }

    public void Dispose()
    {
        _finished.TrySetResult();
        if (_windows is not null)
            SetConsoleCtrlHandler(_windows, false);
        _hangup?.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ConsoleHandler(uint controlType);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
