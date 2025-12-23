using System.Net.Sockets;
using System.Text;

namespace ChatClient
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            string host = args.Length > 0 ? args[0] : "127.0.0.1";
            int port = args.Length > 1 && int.TryParse(args[1], out var p) ? p : 5000;

            using var client = new TcpClient();
            Console.WriteLine($"Connecting to {host}:{port}...");
            await client.ConnectAsync(host, port);

            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true)
            {
                NewLine = "\n",
                AutoFlush = true
            };

            Console.Write("Choose nickname: ");
            string? nick = Console.ReadLine();
            if (!string.IsNullOrWhiteSpace(nick)) await writer.WriteLineAsync($"NICK {nick.Trim()}");

            var receiveTask = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        string? line = await reader.ReadLineAsync();
                        if (line is null) break;

                        PrintServerLine(line);
                    }
                }
                catch { /* server closed */ }
            });

            Console.WriteLine("Type messages and press Enter.");
            Console.WriteLine("Commands: /nick <name>, /w <name> <msg>, /who, /quit");

            while (true)
            {
                string? input = Console.ReadLine();
                if (input is null) break;

                input = input.Trim();
                if (input.Length == 0) continue;

                if (input.StartsWith("/quit", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("QUIT");
                    break;
                }
                else if (input.StartsWith("/nick ", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("NICK " + input[6..].Trim());
                }
                else if (input.StartsWith("/w ", StringComparison.OrdinalIgnoreCase))
                {
                    // /w <to> <msg>
                    var rest = input[3..].Trim();
                    var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        Console.WriteLine("Usage: /w <name> <message>");
                        continue;
                    }
                    await writer.WriteLineAsync($"WHISPER {parts[0]} {parts[1]}");
                }
                else if (input.StartsWith("/who", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("WHO");
                }
                else
                {
                    await writer.WriteLineAsync("SAY " + input);
                }
            }

            try { client.Close(); } catch { }
            await receiveTask;
        }

        private static void PrintServerLine(string line)
        {
            if (line.StartsWith("MSG "))
            {
                // MSG <from> <text>
                var rest = line[4..];
                var parts = rest.Split(' ', 2);
                if (parts.Length == 2)
                    Console.WriteLine($"{parts[0]}: {parts[1]}");
                else
                    Console.WriteLine(line);
            }
            else if (line.StartsWith("PM "))
            {
                var rest = line[3..];
                var parts = rest.Split(' ', 2);
                if (parts.Length == 2)
                    Console.WriteLine($"[PM from {parts[0]}] {parts[1]}");
                else
                    Console.WriteLine(line);
            }
            else if (line.StartsWith("INFO "))
            {
                Console.WriteLine($"[INFO] {line[5..]}");
            }
            else if (line.StartsWith("ERR "))
            {
                Console.WriteLine($"[ERR] {line[4..]}");
            }
            else if (line.StartsWith("USERS "))
            {
                Console.WriteLine($"[USERS] {line[6..]}");
            }
            else
            {
                Console.WriteLine(line);
            }
        }
    }
}