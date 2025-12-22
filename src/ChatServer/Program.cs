using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Text;

namespace ChatServer
{
    public static class Program
    {
        private static readonly ConcurrentDictionary<string, ClientConnection> ClientsByName = new(StringComparer.OrdinalIgnoreCase);

        public static async Task Main(string[] args)
        {
            int port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 5000;
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();

            Console.WriteLine($"ChatServer listening on 0.0.0.0:{port}");
            Console.WriteLine("Press Ctrl+C to stop.");

            while (true)
            {
                TcpClient tcpClient = await listener.AcceptTcpClientAsync();
                _ = Task.Run(() => HandleClientAsync(tcpClient));
            }
        }

        private static async Task HandleClientAsync(TcpClient tcpClient)
        {
            var client = new ClientConnection(tcpClient);

            try
            {
                await client.SendAsync("INFO Welcome. Set your name with: NICK <name>");
                await client.SendAsync("INFO Commands: NICK, SAY, WHISPER, WHO, QUIT");

                while (true)
                {
                    string? line = await client.ReadLineAsync();
                    if (line is null) break;

                    line = line.Trim();
                    if (line.Length == 0) continue;

                    var (cmd, content) = SplitCommand(line);

                    switch (cmd.ToUpperInvariant())
                    {
                        case "NICK":
                            await HandleNickAsync(client, content);
                            break;
                        case "SAY":
                            await HandleSayAsync(client, content);
                            break;
                        case "WHISPER":
                            await HandleWhisperAsync(client, content);
                            break;
                        case "WHO":
                            await HandleWhoAsync(client);
                            break;
                        case "QUIT":
                            await client.SendAsync("INFO bye.");
                            break;
                        default:
                            await client.SendAsync($"ERR Unknown command: {cmd}");
                            break;
                    }
                }
            }
            catch (IOException)
            {
                // client disconnected abruptly
            }
            catch (ObjectDisposedException)
            {
                // socket closed
            }
            catch (Exception e)
            {
                Console.WriteLine($"[Server] Client error: {e}");
            }
            finally
            {
                await DisconnectAsync(client);
            }
        }

        private static async Task HandleNickAsync(ClientConnection client, string content)
        {
            string name = content.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                await client.SendAsync("ERR Usage: NICK <name>");
                return;
            }
            if (!IsValidName(name))
            {
                await client.SendAsync("ERR Name must be 2-16 chars: letters/numbers/_ only.");
                return;
            }

            // if already name, then remove old name
            if (!string.IsNullOrEmpty(client.Name))
            {
                ClientsByName.TryRemove(client.Name, out _);
            }

            // Make sure names are unique
            if (!ClientsByName.TryAdd(name, client))
            {
                await client.SendAsync("ERR Name already taken.");
                client.Name = null;
                return;
            }

            client.Name = name;

            await client.SendAsync($"INFO You are now '{name}'.");
            await BroadcastAsync($"INFO '{name}' just joined.", except: client);
            await BroadcastUserListAsync();
        }

        private static async Task HandleSayAsync(ClientConnection client, string content)
        {
            if (!EnsureNamed(client)) return;

            string msg = content.Trim();
            if (msg.Length == 0)
            {
                await client.SendAsync("ERR Usage: SAY <message>");
                return;
            }

            await BroadcastAsync($"MSG {client.Name} {msg}");
        }

        private static async Task HandleWhisperAsync(ClientConnection client, string content)
        {
            if (!EnsureNamed(client)) return;

            // WHISPER <to> <text...>
            var parts = content.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await client.SendAsync("ERR Usage: WHISPER <to> <message>");
                return;
            }

            string to = parts[0];
            string msg = parts[1];

            if (!ClientsByName.TryGetValue(to, out var target))
            {
                await client.SendAsync($"ERR User '{to}' not found.");
                return;
            }

            await target.SendAsync($"PM {client.Name} {msg}");
            await client.SendAsync($"INFO (to {to}) {msg}");
        }

        private static async Task HandleWhoAsync(ClientConnection client)
        {
            var users = ClientsByName.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            await client.SendAsync("USERS " + string.Join(",", users));
        }

        private static async Task DisconnectAsync(ClientConnection client)
        {
            string? name = client.Name;

            try { client.Dispose(); } catch { }

            if (!string.IsNullOrEmpty(client.Name))
            {
                ClientsByName.TryRemove(client.Name, out _);
                await BroadcastAsync($"INFO '{client.Name}' left.");
                await BroadcastUserListAsync();
            }
        }

        private static async Task BroadcastAsync(string msg, ClientConnection? except = null)
        {
            var clients = ClientsByName.Values.Distinct().ToArray();
            var tasks = clients
                .Where(c => except is null || !ReferenceEquals(c, except))
                .Select(c => c.SendAsync(msg));
            
            await Task.WhenAll(tasks);
        }

        private static async Task BroadcastUserListAsync()
        {
            var users = ClientsByName.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            await BroadcastAsync("USERS " + string.Join(",", users));
        }

        private static bool EnsureNamed(ClientConnection client)
        {
            if (!string.IsNullOrEmpty(client.Name)) return true;
            _ = client.SendAsync("ERR Set your name first: NICK <name>");
            return false;
        }

        private static bool IsValidName(string name)
        {
            if (name.Length < 2 || name.Length > 16) return false;

            foreach (char c in name)
            {
                bool ok = char.IsLetterOrDigit(c) || c == '_';
                if (!ok) return false;
            }

            return true;
        }

        private static (string, string) SplitCommand(string line)
        {
            int idx = line.IndexOf(' ');
            if (idx < 0) return (line, "");
            return (line[..idx], line[(idx + 1)..]);
        }
    }

    internal sealed class ClientConnection : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public string? Name { get; set; }

        public ClientConnection(TcpClient client)
        {
            _client = client;
            _client.NoDelay = true;
            _stream = _client.GetStream();

            _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(_stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true)
            {
                NewLine = "\n",
                AutoFlush = true
            };
        }

        public async Task<string?> ReadLineAsync() => await _reader.ReadLineAsync();

        public async Task SendAsync(string line)
        {
            await _sendLock.WaitAsync();
            try
            {
                await _writer.WriteLineAsync(line);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose()
        {
            try { _stream.Close(); } catch { }
            try { _client.Close(); } catch { }
            _sendLock.Dispose();
        }
    }
}