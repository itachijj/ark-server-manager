using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ArkManager;

/// <summary>In-process UI integration checks with an isolated ephemeral loopback endpoint.</summary>
public partial class MainWindow
{
    async Task UiRconTest()
    {
        var results = new List<string>();
        await using var server = new UiMockServer();
        void Assert(bool condition, string message) { if (!condition) throw new Exception(message); results.Add("PASS: " + message); }
        try
        {
            Assert(!IsConnected && players.Count == 0, "startup disconnected without automatic connection");
            var profile = new ServerProfile { Id = "loopback-test", Name = "TEST LOOPBACK ONLY", ChatName = "Admin", Edition = "ASE", Host = "127.0.0.1", Port = server.Port };
            state.Profiles = [profile]; state.SelectedId = profile.Id; passwords[profile.Id] = "test-only-password";
            await ConnectClicked(); poll.Stop();
            Assert(IsConnected && players.Count == 1 && players[0].Name == "TEST PLAYER", "UI connect authenticates and obtains real mock response");
            await SendChatMessage("hola desde prueba");
            Assert(server.Commands.Count(c => c == "ServerChat Admin: hola desde prueba") == 1, "normal chat sends one named ServerChat command without confirmation");
            Assert(server.Commands.Count(c => c == "GetChat") == 1 && chatLines.Any(l => l.Contains("SERVER: Admin: hola desde prueba")), "chat transcript refreshes from GetChat after sending");
            ShowChatSnapshot("GetChat", "Server received, But no response!!");
            Assert(chatLines.Count == 1 && chatLines[0].Contains("SERVER: Admin: hola desde prueba"), "generic ARK no-response marker is not rendered as a chat message");
            Navigate("Chat"); await Task.Delay(80);
            var input = this.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark == "Mensaje al servidor…");
            input.Text = "enviado con Enter";
            input.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            for (int i = 0; i < 150 && (server.Commands.Count(c => c == "ServerChat Admin: enviado con Enter") != 1 || server.Commands.Count(c => c == "GetChat") < 2 || input.Text != "" || !chatLines.Any(l => l.Contains("SERVER: Admin: enviado con Enter"))); i++) await Task.Delay(20);
            Assert(server.Commands.Count(c => c == "ServerChat Admin: enviado con Enter") == 1, "Enter sends the named chat exactly once");
            Assert(server.Commands.Count(c => c == "GetChat") == 2 && input.Text == "" && chatLines.Count == 2 && chatLines.Any(l => l.Contains("SERVER: Admin: enviado con Enter")), $"Enter clears input and refreshes the full GetChat transcript (queries={server.Commands.Count(c => c == "GetChat")}, input='{input.Text}', lines={chatLines.Count}, text='{string.Join(" / ", chatLines)}')");
            Assert(IsConnected, "rendering GetChat transcript keeps the RCON session connected");
            for (int i = 0; i < 100 && networkBusy; i++) await Task.Delay(20);
            Navigate("Consola"); await Task.Delay(80);
            var consoleInput = this.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark == "Comando RCON (ej. Teleport)");
            consoleInput.Focus();
            consoleInput.Text = "ListPlayers";
            consoleInput.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            for (int i = 0; i < 150 && server.Commands.Count(c => c == "ListPlayers") < 2; i++) await Task.Delay(20);
            Assert(server.Commands.Count(c => c == "ListPlayers") >= 2, $"console sends a quick query on Enter (sent={server.Commands.Count(c => c == "ListPlayers")}, input='{consoleInput.Text}', commands='{string.Join(" / ", server.Commands)}')");
            var desktop = (IClassicDesktopStyleApplicationLifetime)Avalonia.Application.Current!.ApplicationLifetime!;
            Assert(!desktop.Windows.Any(w => w.Title == "Confirmar acción REAL"), "plain console chat does not open the confirmation dialog");
            for (int i = 0; i < 100 && networkBusy; i++) await Task.Delay(20);
            consoleInput.Text = "RCON: SaveWorld";
            consoleInput.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            for (int i = 0; i < 150 && server.Commands.Count(c => c == "SaveWorld") != 1; i++) await Task.Delay(20);
            Assert(server.Commands.Count(c => c == "SaveWorld") == 1, "RCON-prefixed SaveWorld sends once without a confirmation dialog");
            Assert(!desktop.Windows.Any(w => w.Title == "Confirmar acción REAL"), "SaveWorld does not open the confirmation dialog");
            for (int i = 0; i < 150 && !saveStatusMessage.Contains("World Saved", StringComparison.OrdinalIgnoreCase); i++) await Task.Delay(20);
            Assert(saveStatusMessage.Contains("World Saved", StringComparison.OrdinalIgnoreCase) && saveStatusColor == "#2de637", "SaveWorld displays a green confirmed status when RCON says World Saved");
            for (int i = 0; i < 100 && networkBusy; i++) await Task.Delay(20);
            server.ListPlayersDelayMs = 250;
            var refreshTask = RefreshPlayersClicked();
            Assert(CanSend && !networkBusy, "player refresh leaves other UI actions enabled while waiting on RCON");
            await refreshTask; server.ListPlayersDelayMs = 0;
            await SendChatMessage(" ");
            await SendChatMessage("hola\nDoExit");
            Assert(server.Commands.Count(c => c.StartsWith("ServerChat ")) == 2, "empty and multiline chat are blocked");
            Assert(!server.Commands.Any(c => c == "DoExit"), "chat cannot inject another RCON command");
            selectedAccount = players[0].AccountId; players[0].CharacterId = 123456789; players[0].CharacterIdVerified = true;
            var target = players[0] with { };
            var egg = catalog.Search("ASE", "Dodo Egg").First();
            string command = Commands.Give(target, egg, "ASE", 2, 0, false);
            Navigate("Entregar ítem"); await Task.Delay(80);
            Assert(Content != null && server.Commands.All(c => !c.StartsWith("GiveItem")), "delivery page renders without sending anything");
            var cancel = AnswerConfirmation(false);
            await SendConfirmed(command, "TEST ONLY", target); await cancel;
            Assert(server.Commands.Count(c => c.StartsWith("GiveItem")) == 0, "cancel confirmation sends no mutation");
            var approve = AnswerConfirmation(true);
            await SendDeliveryBatch([(target, command)], "TEST ONLY"); await approve;
            Assert(server.Commands.Count(c => c == command) == 1, "confirmed delivery batch sends exact destination command once");
            Assert(server.Commands.Count(c => c == "ListPlayers") >= 2, "online identity rechecked immediately before delivery");
            server.GroupMode = true;
            await RefreshPlayersClicked();
            Assert(players.Count == 2, "asynchronous player refresh updates the group selection list");
            var secondTarget = players[1]; secondTarget.CharacterId = 987654321; secondTarget.CharacterIdVerified = true;
            var secondCommand = Commands.Give(secondTarget, egg, "ASE", 2, 0, false);
            approve = AnswerConfirmation(true);
            await SendDeliveryBatch([(target, command), (secondTarget with { }, secondCommand)], "TEST GROUP ONLY"); await approve;
            Assert(server.Commands.Count(c => c == command) == 2 && server.Commands.Count(c => c == secondCommand) == 1, "group confirmation sends one exact GiveItem command per selected player");
            server.Online = false;
            approve = AnswerConfirmation(true);
            await SendDeliveryBatch([(target, command)], "TEST ONLY: LEFT PLAYER"); await approve;
            Assert(server.Commands.Count(c => c == command) == 2, "player leaving while confirmation open blocks delivery");
            Assert(!consoleLines.Any(l => l.Contains("test-only-password")), "authentication secret absent from logs");
            Disconnect("Test finished");
            Assert(!IsConnected && players.Count == 0 && consoleLines.Count == 0 && chatLines.Count == 2 && selectedAccount == null, "disconnect clears live session data but preserves chat history");
            var reloaded = new StateStore(store.Path).Load();
            Assert(reloaded.ChatTranscripts.TryGetValue(profile.Id, out var savedTranscript)
                && savedTranscript.Lines.Count == 2 && savedTranscript.Lines.Any(l => l.Contains("SERVER: Admin: enviado con Enter")),
                "chat transcript survives app settings reload");
            Assert(server.Commands.Count(c => c == command) == 2, "no replay on disconnect");
            File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "ui-rcon-test-result.txt"), results.Append("ALL PASS — loopback only, isolated test profile."));
        }
        catch (Exception ex) { Environment.ExitCode = 1; File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "ui-rcon-test-result.txt"), results.Append(ex.ToString())); }
        finally { Close(); }
    }
    async Task AnswerConfirmation(bool accept)
    {
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(20);
            var desktop = (IClassicDesktopStyleApplicationLifetime)Avalonia.Application.Current!.ApplicationLifetime!;
            var dialog = desktop.Windows.FirstOrDefault(w => w.Title == "Confirmar acción REAL");
            if (dialog == null) continue;
            if (!accept) { dialog.Close(false); return; }
            var controls = dialog.GetLogicalDescendants().ToArray();
            var checkbox = controls.OfType<CheckBox>().Single(); checkbox.IsChecked = true;
            var send = controls.OfType<Button>().Single(b => b.Content?.ToString() == "Enviar UNA vez");
            if (!send.IsEnabled) throw new Exception("Confirmation button not enabled after check");
            send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); return;
        }
        throw new Exception("Confirmation modal did not open");
    }
}

sealed class UiMockServer : IAsyncDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    public ConcurrentQueue<string> Commands { get; } = new();
    public volatile bool Online = true;
    public volatile bool GroupMode;
    public volatile int ListPlayersDelayMs;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public UiMockServer()
    {
        listener.Start();
        worker = Task.Run(async () =>
        {
            var handlers = new List<Task>();
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var socket = await listener.AcceptTcpClientAsync(stop.Token);
                    handlers.Add(HandleConnection(socket));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
            finally { await Task.WhenAll(handlers); }
        });
    }
    async Task HandleConnection(TcpClient socket)
    {
        using (socket)
        {
            try
            {
                var stream = socket.GetStream();
                while (!stop.IsCancellationRequested)
                {
                    var packet = await RconClient.ReadAsync(stream, stop.Token);
                    if (packet.Type == 3)
                    {
                        await RconClient.WriteAsync(stream, packet.Id, 0, "", stop.Token);
                        await RconClient.WriteAsync(stream, Encoding.UTF8.GetString(packet.Body) == "test-only-password" ? packet.Id : -1, 2, "", stop.Token);
                    }
                    else if (packet.Type == 0) await RconClient.WriteAsync(stream, packet.Id, 0, "", stop.Token);
                    else if (packet.Type == 2)
                    {
                        var command = Encoding.UTF8.GetString(packet.Body); Commands.Enqueue(command);
                        if (command == "ListPlayers" && ListPlayersDelayMs > 0) await Task.Delay(ListPlayersDelayMs, stop.Token);
                        var response = command == "ListPlayers" ? !Online ? "No Players Connected" : GroupMode ? "0. TEST PLAYER, 76561198000000001\n1. TEST PLAYER TWO, 76561198000000002" : "0. TEST PLAYER, 76561198000000001" :
                            command == "GetChat" ? string.Join("\n", Commands.Where(c => c.StartsWith("ServerChat ")).Select(c => "SERVER: " + c["ServerChat ".Length..])) :
                            command == "SaveWorld" ? "World Saved" : "MOCK TEST RESPONSE ONLY";
                        await RconClient.WriteAsync(stream, packet.Id, 0, response, stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
        }
    }
    public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); await worker; stop.Dispose(); }
}
