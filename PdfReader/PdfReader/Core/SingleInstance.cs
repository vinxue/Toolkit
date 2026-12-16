using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace PdfReader.Core;

/// <summary>Forwards files opened from Explorer to the already running instance.</summary>
public static partial class SingleInstance
{
    private static readonly string Id = "PdfReader." + Environment.UserName;
    private static Mutex? s_mutex;

    public static bool TryClaim()
    {
        s_mutex = new Mutex(true, @"Local\" + Id, out bool created);
        if (!created)
        {
            s_mutex.Dispose();
            s_mutex = null;
        }
        return created;
    }

    public static bool SendToPrimary(IReadOnlyList<string> files)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(3000);
            AllowSetForegroundWindow(-1);
            using var writer = new StreamWriter(client, new UTF8Encoding(false));
            foreach (var file in files) writer.WriteLine(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void StartServer(Action<string[]> onFiles)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(Id, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync();
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var files = new List<string>();
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (line.Length > 0) files.Add(line);
                    }
                    onFiles([.. files]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(500);
                }
            }
        });
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
