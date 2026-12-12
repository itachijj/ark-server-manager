using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ArkManager;

/// <summary>All sockets in this suite bind/connect only to IPv4 loopback, on ephemeral ports.</summary>
static class RconTests
{
    static readonly List<string> report = [];
    static void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); lock (report) report.Add("PASS: " + label); }
    static async Task Throws<T>(Func<Task> work, string label) where T : Exception
    {
        try { await work(); }
        catch (T) { report.Add("PASS: " + label); return; }
        throw new Exception("Expected " + typeof(T).Name + ": " + label);
    }
    public static async Task<int> Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ArkManagerRconTest-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            DomainTests(); SecretTests(folder);
            // Default ARK mode isolates every no-marker reply in a fresh socket.
            await WithMultipleConnections(8, async (s, index, ct) =>
            {
                var auth = await RconClient.ReadAsync(s, ct);
                await RconClient.WriteAsync(s, 0, 0, "", ct);
                await RconClient.WriteAsync(s, auth.Id, 2, "", ct);
                var command = await RconClient.ReadAsync(s, ct);
                Check(command.Type == 2 && Encoding.UTF8.GetString(command.Body) == "ListPlayers", "no extra probe on ARK socket " + index);
                await RconClient.WriteAsync(s, command.Id, 0, "No Players Connected", ct);
                await Task.Delay(200, ct); // keep socket open beyond client's quiet window
            }, async port =>
            {
                using var c = new RconClient { QuietWindow = TimeSpan.FromMilliseconds(25) };
                await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                for (int i = 0; i < 8; i++)
                    Check((await c.ExecuteAsync("ListPlayers")).Text == "No Players Connected", "ARK repeated polling on isolated socket " + i);
                Check(c.Connected && !c.UseResponseProbe, "ARK logical session remains available; no Source probe");
            });
            // A delayed packet sent on the old socket cannot corrupt a later poll.
            await WithMultipleConnections(2, async (s, index, ct) =>
            {
                await Authenticate(s, ct, false);
                var cmd = await RconClient.ReadAsync(s, ct);
                Check(cmd.Type == 2, "command-only mode on connection " + index);
                await RconClient.WriteAsync(s, cmd.Id, 0, index == 0 ? "first" : "second", ct);
                if (index == 0)
                {
                    await Task.Delay(250, ct); // arrives well AFTER client's 60 ms window
                    try { await RconClient.WriteAsync(s, cmd.Id, 0, "late first packet", ct); }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { } // peer deliberately closed the old socket
                }
                else await Task.Delay(250, ct);
            }, async port =>
            {
                using var c = new RconClient { QuietWindow = TimeSpan.FromMilliseconds(60) };
                await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                var first = await c.ExecuteAsync("ListPlayers");
                var second = await c.ExecuteAsync("GetChat");
                Check(first.Text == "first" && second.Text == "second" && c.Connected,
                    "late prior response cannot contaminate next command; no command resent");
            });
            await WithServer(async (s, ct) =>
            {
                await Authenticate(s, ct, true);
                var command = await RconClient.ReadAsync(s, ct);
                Check(command.Type == 2 && Encoding.UTF8.GetString(command.Body) == "ListPlayers", "command packet format");
                var probe = await RconClient.ReadAsync(s, ct);
                var bytes = Encoding.UTF8.GetBytes("0. Jugador ñ, 76561198000000001\n1. Otro, 76561198000000002");
                // TCP fragmentation and a UTF-8 multibyte character split between RCON packets.
                int split = Array.IndexOf(bytes, (byte)0xc3) + 1;
                await FragmentedPacket(s, command.Id, 0, bytes[..split], ct);
                await FragmentedPacket(s, command.Id, 0, bytes[split..], ct);
                await RconClient.WriteAsync(s, probe.Id, 0, "", ct);
                await RconClient.WriteAsync(s, probe.Id, 0, "\0\x01\0\0", ct);
                var second = await RconClient.ReadAsync(s, ct); var secondProbe = await RconClient.ReadAsync(s, ct);
                await RconClient.WriteAsync(s, second.Id, 0, "", ct);
                await RconClient.WriteAsync(s, secondProbe.Id, 0, "", ct);
            }, async port =>
            {
                using var c = Client(); await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                Check(c.Connected, "auth with preceding empty packet");
                var reply = await c.ExecuteAsync("ListPlayers");
                Check(reply.ExplicitBoundary && reply.Text.Contains("Jugador ñ") && PlayerParser.Parse(reply.Text).Count == 2, "fragmented multiframe UTF-8 and matching boundary");
                var empty = await c.ExecuteAsync("SaveWorld");
                Check(empty.Text == "" && empty.ExplicitBoundary, "empty result not replaced by invented success; trailing sentinel drained");
            });
            await WithServer(async (s, ct) =>
            {
                var auth = await RconClient.ReadAsync(s, ct); await RconClient.WriteAsync(s, -1, 2, "", ct);
            }, async port =>
            {
                using var c = Client(); await Throws<UnauthorizedAccessException>(() => c.ConnectAsync("127.0.0.1", port, "bad-test-password"), "auth rejected");
                Check(!c.Connected, "failed auth leaves disconnected");
            });
            await WithServer(async (s, ct) =>
            {
                await Authenticate(s, ct, false);
                var command = await RconClient.ReadAsync(s, ct); await RconClient.ReadAsync(s, ct);
                await RconClient.WriteAsync(s, command.Id, 0, "single response", ct);
                await Task.Delay(700, ct);
            }, async port =>
            {
                using var c = Client(); c.QuietWindow = TimeSpan.FromMilliseconds(70);
                await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                var reply = await c.ExecuteAsync("GetChat");
                Check(!reply.ExplicitBoundary && reply.Text == "single response", "ARK no-probe fallback labeled non-explicit");
            });
            await WithServer(async (s, ct) => { await RconClient.ReadAsync(s, ct); await Task.Delay(1000, ct); }, async port =>
            {
                using var c = Client(); c.Timeout = TimeSpan.FromMilliseconds(120);
                await Throws<OperationCanceledException>(() => c.ConnectAsync("127.0.0.1", port, "test-only-password"), "auth timeout");
                Check(!c.Connected, "auth timeout disconnects");
            });
            int sends = 0;
            await WithServer(async (s, ct) =>
            {
                await Authenticate(s, ct, false); await RconClient.ReadAsync(s, ct); Interlocked.Increment(ref sends);
                await RconClient.ReadAsync(s, ct); await Task.Delay(1500, ct);
            }, async port =>
            {
                using var c = Client(); c.Timeout = TimeSpan.FromMilliseconds(160);
                await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                await Throws<OperationCanceledException>(() => c.ExecuteAsync("SaveWorld"), "command timeout");
                Check(!c.Connected && sends == 1, "no automatic resend after uncertain command");
            });
            await WithServer(async (s, ct) =>
            {
                await Authenticate(s, ct, false); var cmd = await RconClient.ReadAsync(s, ct); await RconClient.ReadAsync(s, ct);
                await RconClient.WriteAsync(s, cmd.Id + 99, 0, "wrong response", ct);
            }, async port =>
            {
                using var c = Client(); await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                try
                {
                    await c.ExecuteAsync("ListPlayers");
                    throw new Exception("Expected out-of-sequence failure");
                }
                catch (IOException ex)
                {
                    Check(ex.Message.Contains("consulta n.º 1") && ex.Message.Contains("esperado ID=") &&
                          ex.Message.Contains("recibido ID=") && ex.Message.Contains("tipo=0") &&
                          ex.Message.Contains("longitud="), "out-of-sequence metadata without command contents");
                }
                Check(!c.Connected, "bad sequence disconnects");
            });
            await WithServer(async (s, ct) =>
            {
                await Authenticate(s, ct, false); await RconClient.ReadAsync(s, ct);
                await s.WriteAsync(new byte[] { 1, 0, 0, 0 }, ct);
            }, async port =>
            {
                using var c = Client(); await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                await Throws<IOException>(() => c.ExecuteAsync("ListPlayers"), "reject undersized frame");
            });
            using (var c = Client())
            {
                await WithServer(async (s, ct) => { await Authenticate(s, ct, false); await RconClient.ReadAsync(s, ct); }, async port =>
                {
                    await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                    await Throws<IOException>(() => c.ExecuteAsync("ListPlayers"), "socket EOF closes session");
                });
                await WithServer(async (s, ct) =>
                {
                    await Authenticate(s, ct, false);
                    for (int i = 0; i < 2; i++)
                    {
                        var command = await RconClient.ReadAsync(s, ct); var probe = await RconClient.ReadAsync(s, ct);
                        await RconClient.WriteAsync(s, command.Id, 0, Encoding.UTF8.GetString(command.Body), ct);
                        await RconClient.WriteAsync(s, probe.Id, 0, "", ct);
                    }
                }, async port =>
                {
                    await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                    var results = await Task.WhenAll(c.ExecuteAsync("ListPlayers"), c.ExecuteAsync("GetChat"));
                    Check(results[0].Text == "ListPlayers" && results[1].Text == "GetChat", "manual reconnect and serialized concurrent requests");
                });
            }
            await WithServer(async (s, ct) => { await Authenticate(s, ct, false); await RconClient.ReadAsync(s, ct); await Task.Delay(1000, ct); }, async port =>
            {
                using var c = Client(); await c.ConnectAsync("127.0.0.1", port, "test-only-password");
                using var cancel = new CancellationTokenSource(80);
                await Throws<OperationCanceledException>(() => c.ExecuteAsync("GetChat", cancel.Token), "in-flight cancellation");
                Check(!c.Connected, "cancelled request cannot contaminate later session");
            });
            File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "rcon-test-result.txt"), report.Append("ALL PASS — local loopback only; no real ARK server contacted."));
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "rcon-test-result.txt"), report.Append(ex.ToString())); return 1;
        }
        finally { Directory.Delete(folder, true); }
    }
    static RconClient Client() => new() { Timeout = TimeSpan.FromSeconds(3), QuietWindow = TimeSpan.FromMilliseconds(120), UseResponseProbe = true };
    static async Task Authenticate(NetworkStream stream, CancellationToken ct, bool preamble)
    {
        var packet = await RconClient.ReadAsync(stream, ct);
        Check(packet.Type == 3 && Encoding.UTF8.GetString(packet.Body) == "test-only-password", "auth packet encoding");
        if (preamble) await RconClient.WriteAsync(stream, packet.Id, 0, "", ct);
        await RconClient.WriteAsync(stream, packet.Id, 2, "", ct);
    }
    static async Task WithMultipleConnections(int count, Func<NetworkStream, int, CancellationToken, Task> serve, Func<int, Task> client)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = Task.Run(async () =>
        {
            var handlers = new List<Task>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var socket = await listener.AcceptTcpClientAsync(stop.Token);
                    int index = i;
                    handlers.Add(Task.Run(async () => { using (socket) await serve(socket.GetStream(), index, stop.Token); }, stop.Token));
                }
                await Task.WhenAll(handlers);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        try { await client(((IPEndPoint)listener.LocalEndpoint).Port); }
        finally { stop.Cancel(); listener.Stop(); await worker; }
    }

    static async Task WithServer(Func<NetworkStream, CancellationToken, Task> serve, Func<int, Task> client)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = Task.Run(async () =>
        {
            try { using var socket = await listener.AcceptTcpClientAsync(stop.Token); await serve(socket.GetStream(), stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        try { await client(((IPEndPoint)listener.LocalEndpoint).Port); }
        finally { stop.Cancel(); listener.Stop(); await worker; }
    }
    static async Task FragmentedPacket(Stream s, int id, int type, byte[] bytes, CancellationToken ct)
    {
        var data = new byte[bytes.Length + 14]; BinaryPrimitives.WriteInt32LittleEndian(data, bytes.Length + 10);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), id); BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), type); bytes.CopyTo(data, 12);
        for (int i = 0; i < data.Length; i += 3) { await s.WriteAsync(data.AsMemory(i, Math.Min(3, data.Length - i)), ct); await Task.Delay(1, ct); }
    }
    static void DomainTests()
    {
        var p = PlayerParser.Parse("0. Name, with comma, 76561198000000001\n1. ASA player, abcdef0123456789abcdef0123456789");
        Check(p.Count == 2 && p[0].Name == "Name, with comma" && !p[0].CharacterIdVerified && p[0].CharacterId == null, "Steam/EOS parsing never infers internal ID from row/account");
        Check(PlayerParser.Parse("No Players Connected").Count == 0, "explicit empty player list");
        void Reject(Action action, string name) { try { action(); } catch (Exception ex) when (ex is ArgumentException or FormatException) { report.Add("PASS: " + name); return; } throw new Exception(name); }
        Reject(() => PlayerParser.Parse("unrecognized reply"), "unknown player format rejected");
        Reject(() => PlayerParser.Parse("0. A, abc\n1. B, abc"), "duplicate online ID rejected");
        var catalog = ItemCatalog.Load();
        Check(catalog.Items.Count >= 500 && catalog.Search("ASE", "huevo").Count() >= 40 && catalog.Search("ASA", "Egg").Count() >= 20, "catalog breadth and bilingual egg search");
        var egg = catalog.Search("ASE", "Dodo Egg").First();
        var gear = catalog.Search("ASE", "").First(i => i.SupportsQuality && i.NumericId != null && i.Editions.Contains("ASA"));
        Check(catalog.Search("ASE", gear.Blueprint).Any(i => i == gear) && catalog.Search("ASE", gear.Code).Any(), "search exact Blueprint and class code");
        Reject(() => Commands.Give(p[0], egg, "ASE", 1, 0, false), "unverified character ID blocks delivery");
        p[0].CharacterId = 123456789; p[0].CharacterIdVerified = true;
        var command = Commands.Give(p[0], egg, "ASE", 3, 0, false);
        Check(command == $"GiveItemToPlayer 123456789 \"{egg.Blueprint}\" 3 0 0", "exact GiveItemToPlayer syntax and quoting");
        Check(Commands.Give(p[0], gear, "ASE", 2, 1.5m, true, true) == $"GiveItemNumToPlayer 123456789 {gear.NumericId} 2 1.5 1", "numeric command with invariant decimal");
        Reject(() => Commands.Give(p[0], egg, "ASE", 0, 0, false), "zero quantity rejected");
        Reject(() => Commands.Give(p[0], egg, "ASE", 1, 20, false), "egg quality rejected");
        Reject(() => Commands.Give(p[0], egg, "ASE", 1, 0, true), "egg blueprint rejected");
        Reject(() => Commands.Give(p[0], gear, "ASA", 1, 0, false, true), "ASE numeric IDs cannot silently cross to ASA");
        Reject(() => Commands.ValidateSingle("SaveWorld|DoExit"), "pipe command injection rejected");
        Reject(() => Commands.ValidateSingle("ListPlayers\nDoExit"), "newline injection rejected");
        Reject(() => Commands.ValidateSingle("enablecheats secret"), "password command blocked from console logs");
        Reject(() => Commands.Give(p[0], gear with { Blueprint = "Blueprint'/Game/x.x'\" | DoExit" }, "ASE", 1, 0, false), "malicious path rejected");
        Check(Commands.AccountAction("KickPlayer", p[0]).EndsWith(p[0].AccountId), "kick uses account ID not character ID");
    }
    static void SecretTests(string folder)
    {
        var secrets = new SecretStore(Path.Combine(folder, "secrets")); const string value = "dummy-secret-ñ-only-test";
        secrets.Save("profile", value); Check(secrets.Read("profile") == value, "DPAPI current user save/read");
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(secrets.FileFor("profile"))).Contains(value), "DPAPI file not plaintext");
        var store = new StateStore(Path.Combine(folder, "settings.json")); var state = new Settings(); state.Profiles[0].RememberPassword = true; store.Save(state);
        Check(store.Load().Profiles[0].RememberPassword && !File.ReadAllText(store.Path).Contains(value), "profile preference persisted without secret");
        secrets.Delete("profile"); Check(secrets.Read("profile") == "" && !File.Exists(secrets.FileFor("profile")), "forget deletes protected secret");
    }
}
