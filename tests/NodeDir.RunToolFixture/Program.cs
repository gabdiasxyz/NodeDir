namespace NodeDir.RunToolFixture;

public static class Program
{
    public const string RenderedProgress = "red bright indexed rgb default!\r\n";
    public const string StdoutEnd = "[stdout fixture ends without a newline]";
    public const string StderrEnd = "[stderr fixture ends without a newline]";
    public static string StandardOutput { get; } = "[stdout fixture]\r\n\r\n  leading and trailing spaces  \r\n" +
        string.Concat(Enumerable.Range(0, 1024).Select(i => $"out {i:D4} {new string('x', 54)}  \r\n")) + StdoutEnd;
    public static string StandardError { get; } = "[stderr fixture]\r\n\r\n  another line  \r\n" +
        string.Concat(Enumerable.Range(0, 1024).Select(i => $"err {i:D4} {new string('y', 54)}  \r\n")) + StderrEnd;

    public static int Main(string[] args)
    {
        if (args is not [var gate, var pid, var input] || !File.Exists(input))
            return 20;
        File.WriteAllText(pid, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Console.Out.Write("starting progress\u001b[3");
        Console.Out.Flush();
        WaitFor(gate + ".redraw");
        Console.Out.Write("1m\r\u001b[2Kred \u001b[92mbright \u001b[38;5;201mindexed \u001b[38;2;50;150;240mrgb \u001b[39mdefault?\b!\r");
        Console.Out.Flush();
        WaitFor(gate + ".line");
        Console.Out.Write("\n" + StandardOutput + "\u001b[95m" + Environment.NewLine[0]);
        Console.Out.Flush();
        WaitFor(gate);
        Console.Error.Write(StandardError);
        Console.Error.Flush();
        WaitFor(gate + ".finish");
        Console.Out.Write('\n');
        return 7;

        static void WaitFor(string path)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(path) && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
        }
    }
}
