using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NodeDir.Core;

internal static class ProjectCommands
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private const string Usage = """
        nodedir project read <relative-path.ndir>
        nodedir project validate
        nodedir project write <relative-path.ndir> [--expected-revision <revision>]
        """;

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine($"Usage:\n{Usage}");
            Console.WriteLine("Validate and write take full UTF-8 JSON on stdin. Paths are relative to the current directory.");
            Console.WriteLine("Read returns JSON text and its revision; omit --expected-revision only to create a new file.");
            return 0;
        }
        if (args is not (["read", _] or ["validate"] or ["write", _] or ["write", _, "--expected-revision", _]))
        {
            Console.Error.WriteLine($"Invalid Syntax:\n{Usage}");
            return 2;
        }
        try
        {
            switch (args[0])
            {
                case "read":
                    Write(new ProjectWorkspace(Environment.CurrentDirectory).Read(args[1]));
                    break;
                case "validate":
                    Write(Validate(ReadInput()));
                    break;
                case "write":
                    Write(new ProjectWorkspace(Environment.CurrentDirectory).Write(args[1], ReadInput(), args.Length == 4 ? args[3] : null));
                    break;
            }
            return 0;
        }
        catch (Exception error) when (StartupCommands.IsDocumentError(error))
        {
            Console.Error.WriteLine($"project {args[0]}: {error.Message}");
            return 1;
        }
    }

    internal static ProjectValidation Validate(string json)
    {
        ProjectFile.ValidateDocument(json);
        return new(true);
    }

    private static void Write<T>(T payload) => Console.WriteLine(JsonSerializer.Serialize(payload, Json));

    private static string ReadInput()
    {
        const int maxBytes = ProjectFile.MaxDocumentBytes;
        using var input = Console.OpenStandardInput();
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            if (data.Length + read > maxBytes + 3)
                throw new InvalidDataException($"NodeDir project documents may not exceed {maxBytes} bytes.");
            data.Write(buffer, 0, read);
        }
        var bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
    }
}
