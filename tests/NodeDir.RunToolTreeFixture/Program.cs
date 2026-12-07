using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NodeDir.RunToolTreeFixture;

public static class Program
{
    public static int Main(string[] args)
    {
        var dir = Environment.GetEnvironmentVariable("NODEDIR_TREE_FIXTURE")!;
        if (args is ["burst-child"])
        {
            Marker("child");
            if (!WaitForMarker("burst")) return 1;
            WriteBurst();
            // Stay alive even if Windows can buffer the full burst without blocking this writer.
            Thread.Sleep(20_000);
            return 0;
        }
        if (args is ["burst"])
        {
            WriteBurst();
            return 0;
        }
        if (args is ["unicode", var encoding])
        {
            const string text = "café Ω 😀";
            using var stdout = Console.OpenStandardOutput();
            using var stderr = Console.OpenStandardError();
            if (encoding == "bom")
            {
                stdout.Write(Encoding.Unicode.GetPreamble());
                stderr.Write(Encoding.BigEndianUnicode.GetPreamble());
            }
            stdout.Write((encoding == "utf8" ? Encoding.UTF8 : Encoding.Unicode).GetBytes(text));
            stderr.Write((encoding == "utf8" ? Encoding.UTF8 : Encoding.BigEndianUnicode).GetBytes(text));
            return 0;
        }
        if (args is ["child"])
        {
            Console.Write("child-output");
            Console.Error.Write("child-error");
            Marker("child");
            Thread.Sleep(25_000);
            return 0;
        }
        if (args is ["echo", .. var rest])
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.Write(System.Text.Json.JsonSerializer.Serialize(rest));
            Console.Error.Write($"{Environment.CurrentDirectory}\n{Environment.GetEnvironmentVariable("NODEDIR_TREE_VALUE")}\n{Console.Read()}");
            return 740;
        }
        Marker("root");
        var dotnet = Environment.ProcessPath!;
        var fixture = typeof(Program).Assembly.Location;
        StartDetached(dotnet, fixture, args is ["detached" or "burst-tree"], args is ["burst-tree"] ? "burst-child" : "child");
        return WaitForMarker("release") ? 0 : 1;

        bool WaitForMarker(string name)
        {
            var limit = Stopwatch.StartNew();
            while (limit.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (File.Exists(Path.Combine(dir, name))) return true;
                Thread.Sleep(15);
            }
            return false;
        }

        void Marker(string prefix)
        {
            File.WriteAllText(Path.Combine(dir, prefix + ".tmp"), Environment.ProcessId.ToString());
            File.Move(Path.Combine(dir, prefix + ".tmp"), Path.Combine(dir, prefix));
        }
    }

    private static void WriteBurst()
    {
        Console.OpenStandardOutput().Write(Encoding.UTF8.GetBytes(new string('o', 26_000)));
        Console.OpenStandardError().Write(Encoding.UTF8.GetBytes(new string('e', 26_000)));
    }

    private static void StartDetached(string dotnet, string fixture, bool inheritPipes, string childMode)
    {
        var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
        if (inheritPipes)
        {
            startup.Flags = 0x100;
            startup.Input = GetStdHandle(-10);
            startup.Output = GetStdHandle(-11);
            startup.Error = GetStdHandle(-12);
        }
        if (!CreateProcess(dotnet, new StringBuilder($"\"{dotnet}\" \"{fixture}\" {childMode}"), 0, 0,
            inheritPipes, 8, 0, 0, ref startup, out var child))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(child.Thread);
        CloseHandle(child.Process);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Spawned
    {
        public nint Process, Thread;
        public int Pid, Tid;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int stream);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder line, nint pa, nint ta,
        bool inherit, int flags, nint env, nint cwd, ref Startup startup, out Spawned child);
}
