using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ArkManager;

public partial class MainWindow
{
    RconClient? rcon;
    ServerProfile? connectedProfile;
    CancellationTokenSource sessionCancellation = new();
    SecretStore secrets = null!;
    readonly Dictionary<string, string> passwords = [];
    ItemCatalog catalog = null!;
    readonly List<Button> serverButtons = [];
    readonly List<string> consoleLines = [];
    readonly List<string> chatLines = [];
    List<OnlinePlayer> players = [];
    string? selectedAccount;
    bool networkBusy, connecting, updatingPlayers, playersRefreshInFlight, chatPollingPaused;
    int sessionGeneration;
    DateTime? playersUpdated;
    TextBlock? liveConsole, liveCount, saveStatus;
    StackPanel? liveChatPanel;
    StackPanel? liveChatFilterPanel;
    ScrollViewer? liveChatScroll;
    TextBlock? liveChatStatus;
    string saveStatusMessage = "Guardado: sin consultar", saveStatusColor = "#acbdcc";
    ScrollViewer? consoleScroll;
    ListBox? livePlayers;
    string playerQuery = "";
    DispatcherTimer poll = null!;
    string commandDraft = "", chatDraft = "";
    readonly HashSet<string> chatRecipientAccounts = [];
    bool chatToAll = true;
    Button? chatRecipientButton;
    TextBox? chatMessageInput;
    TextBox? chatFilterInput;
    string chatFilterText = "", chatRoleFilter = "Todos", lastChatResponse = "";
    string loadedChatHistoryProfileId = "";
    string lastOperation = "Conexión";
    readonly List<string> commandHistory = [];
    bool IsConnected => rcon?.Connected == true && connectedProfile != null;
    OnlinePlayer? SelectedPlayer => players.FirstOrDefault(p => p.AccountId == selectedAccount);
    bool CanSend => IsConnected && !networkBusy && !connecting;

    void InitializeRcon()
    {
        secrets = new SecretStore(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(store.Path)!, "secrets"));
        try { catalog = ItemCatalog.Load(); }
        catch { catalog = new(); notice = "No se pudo cargar el catálogo. Revisa catalog.json; no se habilitan entregas."; }
        poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        poll.Tick += async (_, _) =>
        {
            if (!IsConnected || networkBusy || connecting || playersRefreshInFlight) return;
            int generation = sessionGeneration;
            playersRefreshInFlight = true;
            try
            {
                await RefreshPlayersCore();
                // Keep the server transcript fresh so other app instances see new
                // ARK chat even while this window is on another page.
                await ReadChatCore();
                UpdateLive();
            }
            catch (FormatException ex) { if (generation == sessionGeneration) { players.Clear(); selectedAccount = null; playersUpdated = null; Alert(ex.Message); UpdateLive(); } }
            catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
            finally { if (generation == sessionGeneration) playersRefreshInFlight = false; }
        };
        Closed += (_, _) => { ++sessionGeneration; poll.Stop(); toolsScheduler?.Stop(); sessionCancellation.Cancel(); rcon?.Dispose(); passwords.Clear(); };
    }
    bool MayEditProfiles()
    {
        if (!IsConnected && !connecting && !networkBusy) return true;
        Notify("Desconecta antes de cambiar, editar o borrar perfiles."); return false;
    }
    string Redact(string value)
    {
        foreach (var secret in passwords.Values.Where(p => !string.IsNullOrEmpty(p))) value = value.Replace(secret, "[CONTRASEÑA OCULTA]", StringComparison.Ordinal);
        return value;
    }
    void Log(string value, bool chat = false)
    {
        value = Redact(value);
        if (value.Length > 20000) value = value[..20000] + "\n[Visualización recortada a 20000 caracteres]";
        var lines = chat ? chatLines : consoleLines;
        lines.Add((state.Timestamps ? DateTime.Now.ToString("HH:mm:ss") + "  " : "") + value);
        if (lines.Count > 200) lines.RemoveAt(0);
        if (chat) SaveChatHistory();
        UpdateLive();
    }
    void LoadChatHistoryForSelectedProfile()
    {
        var profileId = connectedProfile?.Id ?? state.SelectedId;
        if (loadedChatHistoryProfileId == profileId) return;
        chatLines.Clear(); lastChatResponse = "";
        if (state.ChatTranscripts.TryGetValue(profileId, out var history))
        {
            chatLines.AddRange(history.Lines.TakeLast(200));
            lastChatResponse = string.Join("\n", history.LastServerSnapshot);
        }
        loadedChatHistoryProfileId = profileId;
    }
    void SaveChatHistory()
    {
        var profileId = connectedProfile?.Id ?? state.SelectedId;
        if (string.IsNullOrWhiteSpace(profileId)) return;
        if (!state.ChatTranscripts.TryGetValue(profileId, out var history))
            state.ChatTranscripts[profileId] = history = new ChatTranscript();
        history.Lines = chatLines.TakeLast(200).ToList();
        Persist();
    }
    void ShowChatSnapshot(string command, string response)
    {
        response = Redact(response ?? "");
        var snapshot = response.Replace("\r", "").Split('\n').Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Where(x => !IsRconNoResponseMarker(x)).ToList();
        if (snapshot.Count == 0)
        {
            return;
        }
        var history = state.ChatTranscripts.GetValueOrDefault(connectedProfile?.Id ?? state.SelectedId) ?? new ChatTranscript();
        var previous = history.LastServerSnapshot;
        int overlap = 0;
        for (int count = Math.Min(previous.Count, snapshot.Count); count > 0; count--)
        {
            if (previous.Skip(previous.Count - count).SequenceEqual(snapshot.Take(count), StringComparer.Ordinal))
            { overlap = count; break; }
        }
        var stamp = state.Timestamps ? DateTime.Now.ToString("HH:mm:ss") + "  " : "";
        foreach (var line in snapshot.Skip(overlap)) chatLines.Add(stamp + line);
        if (chatLines.Count > 200) chatLines.RemoveRange(0, chatLines.Count - 200);
        history.LastServerSnapshot = snapshot;
        state.ChatTranscripts[connectedProfile?.Id ?? state.SelectedId] = history;
        lastChatResponse = response;
        SaveChatHistory();
        UpdateLive();
    }
    static bool IsRconNoResponseMarker(string line)
        => Regex.IsMatch(line.Trim(), @"^Server received,\s*but no response!*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    async Task ReadChatCore()
    {
        await ReadChatSafely(manual: false);
    }
    void UpdateChatQueryStatus(string value)
    {
        if (liveChatStatus == null) return;
        liveChatStatus.Text = value;
        liveChatStatus.IsVisible = !string.IsNullOrWhiteSpace(value);
    }
    string DescribeRconException(Exception ex)
    {
        var detail = Redact((ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim());
        if (detail.Length > 240) detail = detail[..240] + "…";
        return string.IsNullOrWhiteSpace(detail) ? ex.GetType().Name : ex.GetType().Name + ": " + detail;
    }
    async Task ReadChatSafely(bool manual)
    {
        if (!manual && chatPollingPaused) return;
        if (!IsConnected || networkBusy || connecting) return;
        if (manual) chatPollingPaused = false;
        int generation = sessionGeneration;
        bool keepStatus = false;
        // Background refreshes share the serialized RCON transport, but must not
        // disable every server action while they wait. Manual GetChat owns the UI lock.
        bool ownsNetworkBusy = manual;
        if (ownsNetworkBusy) { networkBusy = true; UpdateButtons(); }
        if (manual) UpdateChatQueryStatus("Consultando GetChat…");
        try
        {
            RconReply reply;
            try
            {
                reply = await Query("GetChat");
            }
            catch (Exception ex)
            {
                if (generation != sessionGeneration) return;
                chatPollingPaused = true;
                string diagnostic = DescribeRconException(ex);
                // If recovery is needed, briefly lock new actions unless a foreground
                // operation already owns that lock. The RCON client still serializes I/O.
                if (!networkBusy) { networkBusy = true; ownsNetworkBusy = true; UpdateButtons(); }
                try
                {
                    var profile = connectedProfile ?? throw new IOException("No hay un perfil RCON activo para recuperar la sesión.");
                    if (!passwords.TryGetValue(profile.Id, out var password) || string.IsNullOrEmpty(password))
                        throw new IOException("No está disponible la contraseña RCON en memoria.");
                    var recoveredClient = new RconClient();
                    try
                    {
                        await recoveredClient.ConnectAsync(profile.Host, profile.Port, password, sessionCancellation.Token);
                        if (generation != sessionGeneration) { recoveredClient.Dispose(); return; }
                        var failedClient = rcon; rcon = recoveredClient; failedClient?.Dispose();
                    }
                    catch { recoveredClient.Dispose(); throw; }
                }
                catch (Exception recoveryError)
                {
                    ConnectionFailed(new IOException($"GetChat falló ({diagnostic}); tampoco se pudo recuperar RCON ({DescribeRconException(recoveryError)}).", recoveryError));
                    return;
                }

                string message = "GetChat falló; se recuperó RCON. Se pausó la consulta automática del chat hasta el próximo intento manual.";
                Log("ERROR GetChat: " + diagnostic, chat: true);
                Alert(message + " Diagnóstico: " + diagnostic);
                UpdateChatQueryStatus("GetChat falló; RCON sigue conectado. Pulsa Consultar para reintentar.");
                keepStatus = true;
                return;
            }
            if (generation != sessionGeneration) return;
            chatPollingPaused = false; lastChatResponse = "";
            ShowChatSnapshot("GetChat", reply.Text);
        }
        finally
        {
            if (generation == sessionGeneration)
            {
                if (ownsNetworkBusy) { networkBusy = false; UpdateButtons(); }
                if (manual && !keepStatus) UpdateChatQueryStatus("");
            }
        }
    }
    void Alert(string message)
    {
        message = Redact(message); localAlerts.Add(DateTime.Now.ToString("HH:mm:ss") + " · " + message);
        if (localAlerts.Count > 100) localAlerts.RemoveAt(0);
        Notify(message);
    }
    void UpdateButtons() { foreach (var button in serverButtons) button.IsEnabled = CanSend; }
    void UpdateLive()
    {
        if (liveConsole != null)
        {
            liveConsole.Text = consoleLines.Count == 0 ? (IsConnected ? "Autenticado. Esperando comandos." : "Desconectado. Sin respuestas de servidor.") : string.Join("\n", consoleLines);
            // Follow new output only if the user was already at the bottom.
            // This lets the mouse wheel inspect older console lines without snapping back.
            bool followTail = consoleScroll == null || consoleScroll.Extent.Height - consoleScroll.Viewport.Height - consoleScroll.Offset.Y <= 28;
            if (followTail) Dispatcher.UIThread.Post(() => consoleScroll?.ScrollToEnd());
        }
        RefreshChatDisplay();
        if (liveCount != null) liveCount.Text = "Jugadores: " + (playersUpdated != null && IsConnected ? players.Count.ToString() : "—");
        if (livePlayers != null)
        {
            updatingPlayers = true;
            livePlayers.ItemsSource = FilterPlayers().ToArray(); livePlayers.SelectedItem = SelectedPlayer;
            updatingPlayers = false;
        }
        SyncDeliveryPlayers();
        syncTeleportSelection?.Invoke();
        chatRecipientAccounts.IntersectWith(players.Select(p => p.AccountId));
        UpdateChatRecipientLabel();
        UpdateButtons();
    }
    Button AsyncBtn(string title, Func<Task> action, bool server = false, bool primary = false, bool danger = false)
    {
        var button = Btn(title, async () =>
        {
            if (server && !CanSend) { Notify("Espera a que termine la operación o conecta primero."); return; }
            try { await action(); }
            catch (Exception ex) { Alert(ex is ArgumentException or FormatException ? ex.Message : "No se pudo completar la operación local."); }
        }, primary, danger);
        if (server) { serverButtons.Add(button); button.IsEnabled = CanSend; }
        return button;
    }
    Control Toolbar()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto"), Margin = new Thickness(14, 10) };
        var label = T("Servidor:", 14); label.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(label);
        var select = new ComboBox { ItemsSource = state.Profiles, SelectedItem = state.Selected, MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, Background = B(field), Margin = new Thickness(0, 0, 8, 0), IsEnabled = !IsConnected && !connecting && !networkBusy };
        select.SelectionChanged += (_, _) => { if (select.SelectedItem is ServerProfile p && p.Id != state.SelectedId) SelectProfile(p.Id); };
        Grid.SetColumn(select, 1); row.Children.Add(select);
        var badge = new Border { Background = B(IsConnected ? "#072d23" : "#2e261e"), CornerRadius = new CornerRadius(20), Padding = new Thickness(10, 8), Child = T(IsConnected ? "● RCON listo" : connecting ? "● Conectando…" : "● Desconectado", 12, IsConnected ? "#2de637" : "#e9ad5d", true), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(badge, 2); row.Children.Add(badge);
        var connect = AsyncBtn("Conectar", ConnectClicked); connect.IsEnabled = !IsConnected && !connecting && !networkBusy; connect.Margin = new Thickness(6, 0); connect.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(connect, 3); row.Children.Add(connect);
        var disconnect = Btn(connecting ? "Cancelar" : "Desconectar", () => Disconnect("Desconectado por el usuario."), danger: true); disconnect.IsEnabled = IsConnected || connecting; disconnect.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(disconnect, 4); row.Children.Add(disconnect);
        var more = Btn("•••", () => Navigate("Perfiles")); more.Margin = new Thickness(6, 0, 0, 0); more.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(more, 5); row.Children.Add(more);
        return row;
    }
    async Task ConnectClicked()
    {
        if (!MayEditProfiles()) return;
        var profile = state.Selected;
        if (profile == null) { Navigate("Perfiles"); Notify("Crea un perfil primero."); return; }
        if (string.IsNullOrWhiteSpace(profile.Host)) { EditProfile(profile); return; }
        if (!passwords.TryGetValue(profile.Id, out var password) || string.IsNullOrEmpty(password))
        {
            try { password = profile.RememberPassword ? secrets.Read(profile.Id) : ""; }
            catch { Notify("No se pudo descifrar la clave de esta cuenta; vuelve a introducirla en el perfil."); }
            if (string.IsNullOrEmpty(password)) { EditProfile(profile); return; }
            passwords[profile.Id] = password;
        }
        var client = new RconClient(); rcon = client;
        sessionCancellation.Dispose(); sessionCancellation = new CancellationTokenSource();
        int generation = ++sessionGeneration; connecting = true; networkBusy = true;
        connectedProfile = null; Render();
        try
        {
            lastOperation = "Autenticación";
            await client.ConnectAsync(profile.Host, profile.Port, password, sessionCancellation.Token);
            if (generation != sessionGeneration) { client.Dispose(); return; }
            connectedProfile = profile with { }; connecting = false;
            chatPollingPaused = false;
            consoleLines.Clear(); players.Clear(); selectedAccount = null;
            Notify($"RCON autenticado: {profile.Name} · {profile.Host}:{profile.Port}");
            Alert($"RCON conectado: {profile.Name} ({profile.Edition}).");
            Log("Autenticación RCON aceptada. No equivale a confirmar el resultado de comandos posteriores.");
            try { await RefreshPlayersCore(); }
            catch (FormatException ex) { Alert(ex.Message); }
            poll.Start();
        }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally
        {
            if (generation == sessionGeneration) { connecting = false; networkBusy = false; Render(); }
        }
    }
    void Disconnect(string reason)
    {
        bool wasConnected = IsConnected;
        string profileName = connectedProfile?.Name ?? state.Selected?.Name ?? "servidor";
        ++sessionGeneration; sessionCancellation.Cancel(); rcon?.Dispose(); rcon = null; poll.Stop();
        connectedProfile = null; connecting = false; networkBusy = false;
        players.Clear(); selectedAccount = null; playersUpdated = null; consoleLines.Clear();
        deliveryTargetAccounts.Clear(); chatRecipientAccounts.Clear(); chatToAll = true; lastChatResponse = ""; chatFilterText = ""; playersRefreshInFlight = false; chatPollingPaused = false;
        commandDraft = ""; chatDraft = "";
        if (wasConnected && reason.Contains("usuario", StringComparison.OrdinalIgnoreCase))
            Alert($"RCON desconectado de {profileName} por el usuario.");
        Notify(reason); Title = "ITA Dino Manager — Beta · Desconectado"; Render();
    }
    void ConnectionFailed(Exception ex)
    {
        string message = ex switch
        {
            UnauthorizedAccessException => "Autenticación rechazada. Comprueba la contraseña RCON.",
            OperationCanceledException => "Tiempo de espera agotado o conexión cancelada. Si se envió un comando, su resultado es desconocido: no se ha reintentado.",
            SocketException socket => $"Error TCP ({socket.SocketErrorCode}). Revisa host, puerto y firewall.",
            EndOfStreamException => "El servidor cerró el socket RCON mientras se esperaba una respuesta.",
            IOException io => "RCON: " + io.Message,
            _ => "RCON " + DescribeRconException(ex) + ". Resultado de cualquier envío pendiente desconocido; no se ha reintentado."
        };
        message = $"{lastOperation}: {message} No se reenvió ningún comando.";
        Disconnect(message); Alert(message); Render();
    }
    async Task<RconReply> Query(string command, string target = "")
    {
        var client = rcon ?? throw new IOException("Desconectado.");
        lastOperation = command.Split(' ', 2)[0];
        bool writeAction = !new[] { "ListPlayers", "GetChat", "GetGameLog" }.Contains(lastOperation, StringComparer.OrdinalIgnoreCase);
        try
        {
            var result = await client.ExecuteAsync(command, sessionCancellation.Token);
            if (writeAction) RecordActionHistory(command, string.IsNullOrWhiteSpace(result.Text) ? "Respuesta vacía; el resultado no está confirmado." : result.Text, target);
            return result;
        }
        catch (Exception ex)
        {
            if (writeAction) RecordActionHistory(command, "Resultado desconocido: " + DescribeRconException(ex), target);
            throw;
        }
    }
    void OpenAccountProfile(string accountId, string profileUrl = "")
    {
        accountId = accountId.Trim();
        profileUrl = profileUrl.Trim();
        if (profileUrl.Length > 0)
        {
            if (!Uri.TryCreate(profileUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            { Notify("El enlace debe empezar con https:// o http://."); return; }
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); Notify("Abriendo el perfil guardado."); }
            catch (Exception ex) { Notify("No se pudo abrir el perfil: " + ex.Message); }
            return;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(accountId, @"^7656119\d{10}$"))
        {
            try { Process.Start(new ProcessStartInfo("https://steamcommunity.com/profiles/" + accountId) { UseShellExecute = true }); Notify("Abriendo el perfil de Steam."); }
            catch (Exception ex) { Notify("No se pudo abrir Steam: " + ex.Message); }
            return;
        }
        Notify("Este ID no tiene un enlace público directo. Guarda su nombre o perfil externo en «IDs de personaje» para poder abrirlo.");
    }
    void OpenSelectedAccountProfile()
    {
        var player = SelectedPlayer;
        if (player == null) { Notify("Selecciona primero un jugador conectado."); return; }
        var profileId = connectedProfile?.Id ?? state.SelectedId;
        var url = state.ExternalProfiles.TryGetValue(profileId, out var profiles) && profiles.TryGetValue(player.AccountId, out var external)
            ? external.ProfileUrl : "";
        OpenAccountProfile(player.AccountId, url);
    }
    void RecordActionHistory(string command, string result, string target = "")
    {
        var profileId = connectedProfile?.Id ?? state.SelectedId;
        if (string.IsNullOrWhiteSpace(profileId)) return;
        if (string.IsNullOrWhiteSpace(target) && command.StartsWith("Broadcast ", StringComparison.OrdinalIgnoreCase)) target = "Todos";
        if (!state.ActionHistory.TryGetValue(profileId, out var entries)) state.ActionHistory[profileId] = entries = [];
        if (result.Length > 5000) result = result[..5000] + "…";
        entries.Add(new ActionHistoryEntry { At = DateTimeOffset.Now, Target = Redact(target), Command = Redact(command), Result = Redact(result) });
        if (entries.Count > 500) entries.RemoveRange(0, entries.Count - 500);
        Persist();
    }
    async Task RefreshPlayersCore(bool deferJoinWelcome = false)
    {
        int generation = sessionGeneration;
        bool hadSnapshot = playersUpdated != null;
        var previous = players.ToDictionary(p => p.AccountId, p => p);
        var reply = await Query("ListPlayers");
        if (generation != sessionGeneration) throw new OperationCanceledException();
        Log("ListPlayers → " + (string.IsNullOrEmpty(reply.Text) ? "[respuesta vacía]" : reply.Text));
        var next = PlayerParser.Parse(reply.Text);
        foreach (var p in next)
        {
            var old = players.FirstOrDefault(x => x.AccountId == p.AccountId && x.Name == p.Name);
            if (old != null) { p.CharacterId = old.CharacterId; p.CharacterIdVerified = old.CharacterIdVerified; p.CharacterName = old.CharacterName; p.IdentitySource = old.IdentitySource; }
            var serverId = connectedProfile?.Id ?? state.SelectedId;
            var identityScope = IdentityScopeKey(serverId, connectedProfile?.WorldName ?? "");
            if (p.CharacterId is null && state.CharacterIdentities.TryGetValue(identityScope, out var records) && records.TryGetValue(p.AccountId, out var saved))
            {
                p.CharacterId = saved.PlayerDataId;
                p.CharacterName = saved.CharacterName;
                p.IdentitySource = saved.Source;
                p.CharacterIdVerified = saved.IdentityConfirmed
                    && string.Equals(saved.CharacterName, p.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
        OnlinePlayer[] joinedNow = hadSnapshot ? next.Where(p => !previous.ContainsKey(p.AccountId)).ToArray() : Array.Empty<OnlinePlayer>();
        if (hadSnapshot)
        {
            foreach (var joined in joinedNow) Alert($"Entró al servidor: {joined.Name} · {joined.AccountId}");
            foreach (var left in previous.Values.Where(p => !next.Any(p2 => p2.AccountId == p.AccountId))) Alert($"Salió del servidor: {left.Name} · {left.AccountId}");
        }
        players = next; playersUpdated = DateTime.Now;
        deliveryTargetAccounts.IntersectWith(players.Select(p => p.AccountId));
        if (SelectedPlayer == null) selectedAccount = null;
        if (joinedNow.Length > 0)
        {
            if (deferJoinWelcome)
            {
                // Render the fresh list first; an optional welcome message must
                // not make the manual refresh appear stuck while another RCON
                // command is in flight.
                Dispatcher.UIThread.Post(() => _ = SendJoinWelcomeAfterRefresh(generation, joinedNow));
            }
            else await SendJoinWelcome(joinedNow);
        }
    }
    async Task SendJoinWelcomeAfterRefresh(int generation, OnlinePlayer[] joinedNow)
    {
        try
        {
            if (generation == sessionGeneration) await SendJoinWelcome(joinedNow);
        }
        catch (Exception ex)
        {
            if (generation == sessionGeneration) ConnectionFailed(ex);
        }
    }
    async Task RefreshPlayersClicked()
    {
        if (!IsConnected || connecting || playersRefreshInFlight) return;
        int generation = sessionGeneration;
        playersRefreshInFlight = true;
        try { await RefreshPlayersCore(deferJoinWelcome: true); UpdateLive(); }
        catch (FormatException ex) { if (generation == sessionGeneration) { players.Clear(); playersUpdated = null; selectedAccount = null; Alert(ex.Message); UpdateLive(); } }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) playersRefreshInFlight = false; }
    }
    async Task<bool> ConfirmCommand(string command, string details)
    {
        var server = connectedProfile!;
        var dialog = Dialog("Confirmar acción REAL", 760, 520);
        var checkbox = new CheckBox { Content = "He comprobado el servidor, destino y comando exacto." };
        var send = Btn("Enviar UNA vez", () => dialog.Close(true), danger: true); send.IsEnabled = false;
        checkbox.IsCheckedChanged += (_, _) => send.IsEnabled = checkbox.IsChecked == true;
        var preview = new TextBox { Text = command, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 85, FontFamily = new FontFamily("Consolas") };
        dialog.Content = new Border { Padding = new Thickness(24), Child = new ScrollViewer { Content = Stack(T("Acción real en " + server.Name, 22, bold: true), T($"{server.Edition} · {server.Host}:{server.Port}", 15, state.Accent), T(details, 14, muted), preview,
            T("Una respuesta vacía no demuestra que ARK aplicó la acción. Si hay timeout, no se reenvía automáticamente.", 13, muted), checkbox, Row(send, Btn("Cancelar", () => dialog.Close(false)))) } };
        return await dialog.ShowDialog<bool>(this);
    }
    async Task SendConfirmed(string command, string details = "Comando administrativo escrito o seleccionado por el usuario.", OnlinePlayer? target = null)
    {
        if (!CanSend) return;
        Commands.ValidateSingle(command);
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try
        {
            if (!await ConfirmCommand(command, details)) return;
            if (generation != sessionGeneration || !IsConnected) { Notify("La sesión cambió; acción cancelada."); return; }
            if (target != null)
            {
                await RefreshPlayersCore();
                var current = players.FirstOrDefault(p => p.AccountId == target.AccountId && p.Name == target.Name);
                if (current == null || (command.StartsWith("GiveItem", StringComparison.Ordinal) &&
                    (!current.CharacterIdVerified || current.CharacterId != target.CharacterId)))
                { Notify("El destino ya no está online o su ID verificado cambió; no se envió el comando."); return; }
            }
            Log("> " + command);
            var reply = await Query(command, target?.Name ?? "");
            if (generation != sessionGeneration) return;
            Log("Respuesta RCON: " + (string.IsNullOrEmpty(reply.Text) ? "[vacía; aplicación de la acción no confirmada]" : reply.Text));
            Notify(reply.ExplicitBoundary ? "Respuesta RCON recibida. Comprueba el resultado en el juego." : "Respuesta recibida sin marcador final; revisa el resultado en el juego. No se reintentará.");
            if (command.Equals("DoExit", StringComparison.OrdinalIgnoreCase)) Disconnect("Se envió DoExit. Sesión cerrada; comprueba el servidor.");
        }
        catch (FormatException ex) { if (generation == sessionGeneration) { players.Clear(); selectedAccount = null; playersUpdated = null; Alert(ex.Message); } }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateLive(); } }
    }
    async Task SendSaveWorld()
    {
        if (!CanSend) { Notify("Conecta RCON o espera a que finalice la operación anterior."); return; }
        const string command = "SaveWorld";
        int generation = sessionGeneration;
        SetSaveStatus("Guardando… esperando respuesta del servidor", "#e9ad5d");
        networkBusy = true; UpdateButtons();
        try
        {
            Log("> " + command);
            var reply = await Query(command);
            if (generation != sessionGeneration) return;
            Log("Respuesta RCON: " + (string.IsNullOrWhiteSpace(reply.Text) ? "[vacía; comprueba el guardado en la consola del servidor]" : reply.Text));
            if (reply.Text.Contains("World Saved", StringComparison.OrdinalIgnoreCase))
                SetSaveStatus("Guardado confirmado por RCON: World Saved", "#2de637");
            else SetSaveStatus("Guardado no confirmado por la respuesta RCON", "#e9ad5d");
        }
        catch (FormatException ex) { if (generation == sessionGeneration) { SetSaveStatus("Error: guardado no confirmado", "#ff6b6b"); Alert(ex.Message); } }
        catch (Exception ex) { if (generation == sessionGeneration) { SetSaveStatus("Error: guardado no confirmado", "#ff6b6b"); ConnectionFailed(ex); } }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateLive(); } }
    }
    async Task SendTimeOfDay(string time)
    {
        if (!CanSend) { Notify("Conecta RCON o espera a que finalice la operación anterior."); return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(time, @"^(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d$"))
        { Notify("Escribe la hora en formato de 24 horas HH:mm:ss, por ejemplo 18:30:00."); return; }
        var command = "SetTimeOfDay " + time;
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try
        {
            Log("> " + command);
            var reply = await Query(command);
            if (generation != sessionGeneration) return;
            Log("Respuesta RCON: " + (string.IsNullOrWhiteSpace(reply.Text) ? "[vacía; comprueba la hora en el juego]" : reply.Text));
            Notify(reply.ExplicitBoundary ? $"Se solicitó cambiar la hora del mundo a {time}. Comprueba el resultado en el juego." : $"Comando enviado para {time}; respuesta sin confirmación final. Comprueba el resultado en el juego.");
        }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateLive(); } }
    }
    void SetSaveStatus(string message, string color)
    {
        saveStatusMessage = message; saveStatusColor = color;
        if (saveStatus != null) { saveStatus.Text = message; saveStatus.Foreground = B(color); }
    }
    TextBlock SaveStatusView()
    {
        saveStatus = T(saveStatusMessage, 12, saveStatusColor, true);
        return saveStatus;
    }
    void UpdateChatRecipientLabel()
    {
        if (chatRecipientButton != null)
        {
            var target = chatToAll ? null : players.FirstOrDefault(p => chatRecipientAccounts.Contains(p.AccountId));
            chatRecipientButton.Content = chatToAll ? $"Destinatarios: Todos · {players.Count} en línea" : "Privado para: " + (target?.Name ?? "selecciona una persona");
            chatRecipientButton.Background = chatToAll ? B("#102a41") : B("#073b4a");
            chatRecipientButton.Foreground = B(text);
        }
        if (chatMessageInput != null)
            chatMessageInput.Watermark = chatToAll ? "Mensaje al servidor…" : "Mensaje privado…";
    }
    void RefreshChatDisplay()
    {
        if (liveChatPanel == null) return;
        bool followTail = liveChatScroll == null || liveChatScroll.Extent.Height - liveChatScroll.Viewport.Height - liveChatScroll.Offset.Y <= 28;
        liveChatPanel.Children.Clear();
        var messages = VisibleChatMessages().ToArray();
        if (messages.Length == 0)
        {
            var emptyState = Stack(T(string.IsNullOrWhiteSpace(chatFilterText) && chatRoleFilter == "Todos" ? "El chat está vacío por ahora" : "No hay mensajes que coincidan", 16, bold: true),
                T(string.IsNullOrWhiteSpace(chatFilterText) && chatRoleFilter == "Todos" ? "El chat se actualizará automáticamente; también puedes pulsar «Consultar»." : "Cambia el filtro o prueba otro texto.", 13, "#9cb6c8"));
            emptyState.Margin = new Thickness(14, 18);
            liveChatPanel.Children.Add(emptyState);
            return;
        }
        for (int index = 0; index < messages.Length; index++)
        {
            var message = messages[index];
            string color = message.Category switch { "Admin" => "#b87518", "Jugador" => "#08758a", "Error" => "#a33343", "Servidor" => "#5c438c", _ => "#385267" };
            var badge = new Border { Child = T(message.Role, 12, "#f3f8ff", true), Background = B(color), CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 4), VerticalAlignment = VerticalAlignment.Center };
            var time = T(message.Time, 11, "#9cb0c0"); time.FontFamily = new FontFamily("Consolas");
            var avatar = new Border
            {
                Child = T(message.Icon, 19, message.Category == "Admin" ? "#ffc361" : message.Category == "Jugador" ? "#4fe5ed" : "#e8eff8", true),
                Width = 38, Height = 38, CornerRadius = new CornerRadius(8), Background = B("#0b2638"), BorderBrush = B("#21485b"), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var content = new WrapPanel { Orientation = Orientation.Horizontal };
            if (!string.IsNullOrWhiteSpace(message.Sender))
            {
                var sender = T(message.Sender + ":", 14, message.Category == "Admin" ? "#ffb43b" : "#08d7e9", true);
                sender.Margin = new Thickness(0, 0, 7, 0); content.Children.Add(sender);
            }
            content.Children.Add(T(message.Text, 14, "#f3f8ff"));
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("64,84,*"), Margin = new Thickness(0, 0, 0, 3) };
            time.Margin = new Thickness(0, 0, 5, 0); Grid.SetColumn(time, 0); line.Children.Add(time);
            Grid.SetColumn(badge, 1); line.Children.Add(badge);
            Grid.SetColumn(content, 2); line.Children.Add(content);
            var bubble = new Border
            {
                Child = line, Padding = new Thickness(10, 7), Background = B(index % 2 == 0 ? "#061b29" : "#0b2638"),
                BorderBrush = B("#0b2638"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("42,*"), Margin = new Thickness(3, 2) };
            Grid.SetColumn(avatar, 0); row.Children.Add(avatar); Grid.SetColumn(bubble, 1); row.Children.Add(bubble);
            liveChatPanel.Children.Add(row);
        }
        if (followTail) Dispatcher.UIThread.Post(() => liveChatScroll?.ScrollToEnd());
    }
    IEnumerable<ChatDisplayLine> VisibleChatMessages()
        => chatLines.SelectMany(line => line.Replace("\r", "").Split('\n'))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(ParseChatDisplayLine)
            .Where(m => (chatRoleFilter == "Todos" || m.Category == chatRoleFilter)
                && (string.IsNullOrWhiteSpace(chatFilterText)
                    || (m.Time + " " + m.Sender + " " + m.Role + " " + m.Text).Contains(chatFilterText, StringComparison.OrdinalIgnoreCase)));
    sealed record ChatDisplayLine(string Time, string Sender, string Role, string Category, string Icon, string Text);
    ChatDisplayLine ParseChatDisplayLine(string line)
    {
        var timeMatch = Regex.Match(line, @"^(?<time>\d{2}:\d{2}:\d{2})\s+(?<text>.*)$");
        string time = timeMatch.Success ? timeMatch.Groups["time"].Value : "";
        string textValue = timeMatch.Success ? timeMatch.Groups["text"].Value : line;
        textValue = Regex.Replace(textValue, @"^GetChat\s*(?:→|->)\s*", "", RegexOptions.IgnoreCase);
        if (Regex.IsMatch(textValue, @"(?:^|\b)(?:ERROR|EXCEPTION|TIMED?\s*OUT|FAILED|FAILURE|CONNECTION\s+REFUSED|NO\s+SE\s+PUDO)(?:\b|:)", RegexOptions.IgnoreCase))
            return new(time, "", "Error", "Error", "!", textValue);
        var serverMatch = Regex.Match(textValue, @"^SERVER:\s*(?<text>.*)$", RegexOptions.IgnoreCase);
        if (serverMatch.Success)
        {
            var serverText = serverMatch.Groups["text"].Value;
            var attributed = Regex.Match(serverText, @"^(?<sender>[^:]{1,48}):\s*(?<text>.*)$");
            if (attributed.Success)
                return new(time, attributed.Groups["sender"].Value.Trim(), "Servidor", "Servidor", "▤", attributed.Groups["text"].Value);
            return new(time, "", "Servidor", "Servidor", "▤", serverText);
        }
        var adminMatch = Regex.Match(textValue, @"^(?:\[ADMIN\]|ADMINISTRADOR:|ADMIN:)\s*(?<text>.*)$", RegexOptions.IgnoreCase);
        if (adminMatch.Success) return new(time, "", "Admin", "Admin", "♛", adminMatch.Groups["text"].Value);
        var playerMatch = Regex.Match(textValue, @"^(?<sender>[^:]{1,48}):\s*(?<text>.*)$");
        if (playerMatch.Success && !playerMatch.Groups["sender"].Value.Equals("AdminCmd", StringComparison.OrdinalIgnoreCase))
            return new(time, playerMatch.Groups["sender"].Value.Trim(), "Jugador", "Jugador", "♟", playerMatch.Groups["text"].Value);
        return new(time, "", "Mensaje", "Neutro", "•", textValue);
    }
    async Task SaveChatTranscript()
    {
        var messages = VisibleChatMessages().ToArray();
        if (messages.Length == 0) { Notify("No hay mensajes visibles para guardar."); return; }
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider == null || !provider.CanSave) { Notify("No está disponible el guardado de archivos en este equipo."); return; }
        try
        {
            var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Guardar historial de chat",
                SuggestedFileName = "chat-ark-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Texto") { Patterns = ["*.txt"] }]
            });
            if (file == null) return;
            var path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) { Notify("No se pudo obtener una ruta local para guardar el historial."); return; }
            var export = messages.Select(m => $"{m.Time} [{m.Role}]{(string.IsNullOrWhiteSpace(m.Sender) ? "" : " " + m.Sender + ":")} {m.Text}");
            await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, export));
            Notify("Historial de chat guardado.");
        }
        catch (Exception ex) { Alert("No se pudo guardar el historial: " + ex.Message); }
    }
    async Task ExportActionHistory()
    {
        var entries = state.ActionHistory.GetValueOrDefault(state.SelectedId) ?? [];
        if (entries.Count == 0) { Notify("No hay acciones para exportar en este perfil."); return; }
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider == null || !provider.CanSave) { Notify("No está disponible el guardado de archivos en este equipo."); return; }
        try
        {
            var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Exportar historial RCON",
                SuggestedFileName = "acciones-rcon-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".csv",
                DefaultExtension = "csv",
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
            });
            if (file == null) return;
            var path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) { Notify("No se pudo obtener la ruta del archivo."); return; }
            static string Csv(string value) => "\"" + value.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
            var rows = new List<string> { "Fecha,Destinatario,Comando,Respuesta" };
            rows.AddRange(entries.Select(e => string.Join(",", Csv(e.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")), Csv(e.Target), Csv(e.Command), Csv(e.Result))));
            await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, rows), new System.Text.UTF8Encoding(true));
            Notify("Historial RCON exportado.");
        }
        catch (Exception ex) { Alert("No se pudo exportar el historial: " + ex.Message); }
    }
    void ShowChatEmojiPicker()
    {
        if (chatMessageInput == null) return;
        var dialog = Dialog("Insertar emoji", 450, 170);
        var input = chatMessageInput;
        var emojis = new[] { "😀", "😂", "❤️", "🔥", "👍", "🎉", "😎", "🙏" };
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var emoji in emojis)
            buttons.Children.Add(Btn(emoji, () =>
            {
                int caret = input.CaretIndex;
                string current = input.Text ?? "";
                input.Text = current.Insert(caret, emoji);
                input.CaretIndex = caret + emoji.Length;
                input.Focus(); dialog.Close();
            }));
        dialog.Content = new Border { Padding = new Thickness(20), Child = Stack(T("Elige un emoji para el mensaje", 18, bold: true), buttons, Btn("Cerrar", () => dialog.Close())) };
        _ = dialog.ShowDialog(this);
    }
    async Task ChooseChatRecipients()
    {
        var dialog = Dialog("Enviar mensaje a", 480, 300);
        var online = players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var options = new[] { "Todos los jugadores · público" }.Concat(online.Select(p => p.Name + " · privado")).ToArray();
        int currentIndex = chatToAll ? 0 : Math.Max(0, Array.FindIndex(online, p => chatRecipientAccounts.Contains(p.AccountId)) + 1);
        var recipient = new ComboBox { ItemsSource = options, SelectedIndex = Math.Min(currentIndex, options.Length - 1), HorizontalAlignment = HorizontalAlignment.Stretch };
        var hint = T(online.Length == 0 ? "No hay jugadores conectados; puedes enviar a todos." : "Elige Todos para un mensaje público o una persona para escribirle en privado.", 13, "#9cb6c8");
        var save = Btn("Usar destinatario", () => dialog.Close(true), true);
        dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(T("¿Quién recibirá el mensaje?", 20, bold: true), recipient, hint, Row(save, Btn("Cancelar", () => dialog.Close(false)))) };
        if (await dialog.ShowDialog<bool>(this))
        {
            chatToAll = recipient.SelectedIndex <= 0;
            chatRecipientAccounts.Clear();
            if (!chatToAll && recipient.SelectedIndex - 1 < online.Length)
                chatRecipientAccounts.Add(online[recipient.SelectedIndex - 1].AccountId);
            else if (!chatToAll) chatToAll = true;
            UpdateChatRecipientLabel();
            Notify(chatToAll ? "Destino: todos los jugadores; mensaje público." : "Destino: " + online[recipient.SelectedIndex - 1].Name + "; mensaje privado.");
        }
    }
    // Global chat uses ServerChat; private messages use the selected connected account IDs.
    async Task SendChatMessage(string draft, TextBox? input = null)
    {
        if (!CanSend) { Notify("Conecta RCON o espera a que finalice la operación anterior."); return; }
        string message = draft.Trim();
        if (message.Length == 0) { Notify("Escribe un mensaje antes de enviarlo."); return; }
        string chatName = ChatSenderName();
        if (message.Length + chatName.Length + 2 > 240) { Notify("El mensaje supera 240 caracteres al agregar el nombre del remitente."); return; }
        var targets = chatToAll ? Array.Empty<OnlinePlayer>() : players.Where(p => chatRecipientAccounts.Contains(p.AccountId)).ToArray();
        if (!chatToAll && targets.Length == 0) { Notify("Elige al menos una persona conectada para el mensaje privado."); return; }
        string outgoingMessage = chatName + ": " + message;
        try { Commands.ValidateSingle(chatToAll ? "ServerChat " + outgoingMessage : "ServerChatTo \"" + targets[0].AccountId + "\" " + outgoingMessage); }
        catch (ArgumentException ex) { Notify(ex.Message); return; }

        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try
        {
            if (chatToAll)
            {
                var command = "ServerChat " + outgoingMessage;
                Log("> " + command);
                var reply = await Query(command, "Todos");
                if (generation != sessionGeneration) return;
                Log("Respuesta RCON (chat): " + (string.IsNullOrEmpty(reply.Text) ? "[vacía; entrega en juego no confirmada]" : reply.Text));
            }
            else
            {
                await RefreshPlayersCore();
                if (generation != sessionGeneration) return;
                var liveTargets = targets.Select(t => players.FirstOrDefault(p => p.AccountId == t.AccountId && p.Name == t.Name)).ToArray();
                if (liveTargets.Any(p => p == null)) { Notify("No se enviaron los privados: una persona ya no está conectada. Actualiza la lista y vuelve a seleccionar destinatarios."); return; }
                int sent = 0;
                foreach (var target in liveTargets.Cast<OnlinePlayer>())
                {
                    var command = "ServerChatTo \"" + target.AccountId + "\" " + outgoingMessage;
                    Commands.ValidateSingle(command);
                    Log("> Privado a " + target.Name + " (" + target.AccountId + "): " + message);
                    var reply = await Query(command, target.Name);
                    if (generation != sessionGeneration) return;
                    Log("Respuesta RCON (privado): " + (string.IsNullOrWhiteSpace(reply.Text) ? "[vacía; entrega no confirmada]" : reply.Text));
                    sent++;
                }
                if (chatDraft.Trim() == message) chatDraft = "";
                if (input != null && input.Text?.Trim() == message) input.Text = "";
                Notify("Se enviaron " + sent + " mensaje(s) privado(s) por RCON. Confirma con los destinatarios que los recibieron.");
                return;
            }
            // Refresh global transcript only for public messages; private messages do not belong in GetChat.
            if (chatDraft.Trim() == message) chatDraft = "";
            if (input != null && input.Text?.Trim() == message) input.Text = "";
            var chat = await Query("GetChat");
            if (generation != sessionGeneration) return;
            ShowChatSnapshot("GetChat", chat.Text);
            Notify("Mensaje global enviado y chat actualizado. En el juego aparecerá con el prefijo SERVER.");
        }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateButtons(); } }
    }

    string ChatSenderName()
    {
        var name = connectedProfile?.ChatName.Trim() ?? "";
        if (name.Length == 0) name = Environment.UserName.Trim();
        name = Regex.Replace(name, @"[^\p{L}\p{N} _.-]", "_").Trim();
        if (name.Length > 32) name = name[..32].Trim();
        return string.IsNullOrWhiteSpace(name) ? "Admin" : name;
    }

    async Task ReadCommand(string command, bool chat = false)
    {
        if (!CanSend) return;
        if (chat && command.Equals("GetChat", StringComparison.OrdinalIgnoreCase)) { await ReadChatSafely(manual: true); return; }
        if (command == "ListPlayers") { await RefreshPlayersClicked(); return; }
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try { var reply = await Query(command); if (generation == sessionGeneration) { if (chat) ShowChatSnapshot(command, reply.Text); else Log(command + " → " + (string.IsNullOrEmpty(reply.Text) ? "[respuesta vacía]" : reply.Text)); } }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateButtons(); } }
    }
    async Task ChooseCustomTimeOfDay()
    {
        var dialog = Dialog("Cambiar hora del mundo", 430, 260);
        var time = Input("12:00:00", "HH:mm:ss, formato de 24 horas");
        var apply = Btn("Aplicar hora", () => dialog.Close(true), true);
        dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(
            T("Escribe la hora del mundo", 20, bold: true),
            T("Usa horas de 00:00:00 a 23:59:59.", 13, muted), time,
            Row(apply, Btn("Cancelar", () => dialog.Close(false)))) };
        if (await dialog.ShowDialog<bool>(this)) await SendTimeOfDay(time.Text?.Trim() ?? "");
    }
    Control ConsoleCard()
    {
        liveConsole = T(consoleLines.Count > 0 ? string.Join("\n", consoleLines) : "Desconectado. Sin respuestas del servidor.", 13, muted); liveConsole.FontFamily = new FontFamily("Consolas"); liveConsole.Margin = new Thickness(12);
        consoleScroll = new ScrollViewer { Content = liveConsole, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        var input = Input(commandDraft, "Comando RCON (ej. Teleport)"); input.IsEnabled = IsConnected;
        var suggestions = new StackPanel { Spacing = 4 };
        var suggestionBorder = new Border { Child = suggestions, Padding = new Thickness(8), Background = B(panel), BorderBrush = B(line), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), IsVisible = false };
        (string Command, string Help)[] activeSuggestions = [];
        var commandSuggestions = new (string Command, string Help)[]
        {
            ("ListPlayers", "Consultar jugadores conectados"), ("SaveWorld", "Guardar el mundo"),
            ("GetChat", "Consultar el chat del servidor"), ("GetGameLog", "Consultar el registro"),
            ("SetTimeOfDay 06:00:00", "Cambiar a amanecer"), ("SetTimeOfDay 12:00:00", "Cambiar a mediodía"),
            ("SetTimeOfDay 18:00:00", "Cambiar a atardecer"), ("SetTimeOfDay 00:00:00", "Cambiar a medianoche"),
            ("Teleport", "Comando RCON; requiere confirmación")
        };
        void UpdateSuggestions(string value)
        {
            suggestions.Children.Clear();
            var query = value.Trim();
            if (query.Length < 2) { suggestionBorder.IsVisible = false; return; }
            var matches = commandSuggestions.Where(x => x.Command.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                && !x.Command.Equals(query, StringComparison.OrdinalIgnoreCase)).Take(5).ToArray();
            activeSuggestions = matches;
            foreach (var candidate in matches)
            {
                var suggestion = Btn(candidate.Command + "   ·   " + candidate.Help, () =>
                {
                    input.Text = candidate.Command; input.CaretIndex = input.Text?.Length ?? 0; input.Focus(); suggestionBorder.IsVisible = false;
                });
                suggestion.HorizontalContentAlignment = HorizontalAlignment.Left;
                suggestions.Children.Add(suggestion);
            }
            suggestionBorder.IsVisible = matches.Length > 0;
        }
        input.TextChanged += (_, _) => { commandDraft = input.Text ?? ""; UpdateSuggestions(commandDraft); };
        async Task SendDraft()
        {
            var draft = (input.Text ?? commandDraft).Trim(); commandDraft = draft;
            if (draft.Length == 0) return;
            var command = draft.StartsWith("RCON:", StringComparison.OrdinalIgnoreCase) ? draft[5..].Trim() : draft;
            if (command.Length == 0) { Notify("Después de RCON: escribe el comando."); return; }
            Commands.ValidateSingle(command);
            var name = command.Split(' ', 2)[0];
            if (name.Equals("ListPlayers", StringComparison.OrdinalIgnoreCase) || name.Equals("GetChat", StringComparison.OrdinalIgnoreCase) || name.Equals("GetGameLog", StringComparison.OrdinalIgnoreCase))
                await ReadCommand(command, name.Equals("GetChat", StringComparison.OrdinalIgnoreCase));
            else if (name.Equals("SaveWorld", StringComparison.OrdinalIgnoreCase)) await SendSaveWorld();
            else if (name.Equals("SetTimeOfDay", StringComparison.OrdinalIgnoreCase))
                await SendTimeOfDay(command.Split(' ', 2).Skip(1).FirstOrDefault()?.Trim() ?? "");
            else await SendConfirmed(command);
            commandHistory.Add(command); if (commandHistory.Count > 100) commandHistory.RemoveAt(0);
        }
        var entry = new StackPanel { Spacing = 5 };
        entry.Children.Add(suggestionBorder); entry.Children.Add(input);
        entry.Children.Add(T("Solo comandos RCON aquí. El chat y los mensajes privados están en la pestaña Chat.", 11, muted));
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,44,44,44"), Margin = new Thickness(12, 10) }; footer.Children.Add(entry);
        input.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Down && suggestionBorder.IsVisible && activeSuggestions.FirstOrDefault() is var first && !string.IsNullOrEmpty(first.Command))
            {
                e.Handled = true; input.Text = first.Command; input.CaretIndex = input.Text.Length; input.Focus(); return;
            }
            if (e.Key != Key.Enter) return;
            if (suggestionBorder.IsVisible && activeSuggestions.Length > 0)
            { e.Handled = true; input.Text = activeSuggestions[0].Command; input.CaretIndex = input.Text.Length; input.Focus(); return; }
            e.Handled = true;
            try { await SendDraft(); }
            catch (Exception ex) { Alert(ex is ArgumentException or FormatException ? ex.Message : "No se pudo completar la operación local."); }
        };
        var favorite = Btn("☆", () => _ = SaveQuickCommandFavorite(input.Text ?? "")); ToolTip.SetTip(favorite, "Guardar comando en favoritos"); Grid.SetColumn(favorite, 1); footer.Children.Add(favorite);
        var history = Btn("◴", () => input.Text = commandHistory.LastOrDefault() ?? ""); ToolTip.SetTip(history, "Usar último comando"); Grid.SetColumn(history, 2); footer.Children.Add(history);
        var send = AsyncBtn("➤", SendDraft, true); Grid.SetColumn(send, 3); footer.Children.Add(send);
        return Card("▤  Consola RCON", consoleScroll, footer);
    }
    Control QuickCommandsCard()
    {
        var body = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
        body.Children.Add(T("Consultas del servidor", 14, muted, true));
        body.Children.Add(Row(
            AsyncBtn("ListPlayers", RefreshPlayersClicked, true),
            AsyncBtn("SaveWorld", SendSaveWorld, true),
            AsyncBtn("GetChat", () => ReadCommand("GetChat", true), true),
            AsyncBtn("GetGameLog", () => ReadCommand("GetGameLog"), true)));
        body.Children.Add(SaveStatusView());
        body.Children.Add(T("Hora del mundo", 14, muted, true));
        body.Children.Add(Row(
            AsyncBtn("Amanecer · 06:00", () => SendTimeOfDay("06:00:00"), true),
            AsyncBtn("Mediodía · 12:00", () => SendTimeOfDay("12:00:00"), true),
            AsyncBtn("Noche · 00:00", () => SendTimeOfDay("00:00:00"), true),
            AsyncBtn("Otra hora…", ChooseCustomTimeOfDay, true, true)));
        var announcement = Input(placeholder: "Anuncio para todos…"); announcement.Width = 260;
        body.Children.Add(T("Anuncio global", 14, muted, true));
        body.Children.Add(Row(announcement, AsyncBtn("Enviar anuncio", () => SendBroadcast(announcement), true, true)));
        body.Children.Add(AsyncBtn("Cerrar servidor", () => SendConfirmed("DoExit", "Cierra el servidor. No se promete un reinicio automático ni un guardado previo."), true, danger: true));
        body.Children.Add(T("Tus comandos favoritos", 14, muted, true));
        if (state.SavedQuickCommands.Count == 0) body.Children.Add(T("Pulsa ☆ junto a la consola para guardar un comando aquí.", 12, muted));
        foreach (var saved in state.SavedQuickCommands.ToArray())
        {
            var favoriteRow = Row(AsyncBtn("☆  " + saved.Name, () => ExecuteQuickCommand(saved), true), Btn("×", () => RemoveQuickCommandFavorite(saved)));
            body.Children.Add(favoriteRow);
        }
        body.Children.Add(T("Las consultas y la hora se envían directo. Anuncios y cierre piden confirmación.", 12, muted));
        return Card("ϟ  Comandos rápidos", new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
    }
    async Task SaveQuickCommandFavorite(string rawCommand)
    {
        var command = rawCommand.Trim();
        if (command.StartsWith("RCON:", StringComparison.OrdinalIgnoreCase)) command = command[5..].Trim();
        try { Commands.ValidateSingle(command); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { Notify(ex.Message); return; }
        var commandInput = Input(command); commandInput.IsReadOnly = true;
        var nameInput = Input(command.Split(' ', 2)[0], "Nombre del favorito");
        var dialog = Dialog("Guardar comando favorito", 500, 250);
        dialog.Content = new Border { Padding = new Thickness(20), Child = Stack(
            T("Dale un nombre corto", 20, bold: true), T("El comando se ejecutará con las mismas confirmaciones de seguridad.", 13, muted),
            nameInput, commandInput, Row(Btn("Guardar", () => dialog.Close(true), true), Btn("Cancelar", () => dialog.Close(false)))) };
        if (!await dialog.ShowDialog<bool>(this)) return;
        var name = nameInput.Text?.Trim() ?? "";
        if (name.Length is < 1 or > 32) { Notify("El nombre debe tener entre 1 y 32 caracteres."); return; }
        if (state.SavedQuickCommands.Count >= 30) { Notify("Ya tienes 30 favoritos. Borra uno antes de guardar otro."); return; }
        if (state.SavedQuickCommands.Any(x => x.Command.Equals(command, StringComparison.OrdinalIgnoreCase)))
        { Notify("Ese comando ya está guardado en favoritos."); return; }
        state.SavedQuickCommands.Add(new SavedQuickCommand { Name = name, Command = command });
        if (!Persist()) { state.SavedQuickCommands.RemoveAt(state.SavedQuickCommands.Count - 1); return; }
        Notify("Comando agregado a favoritos."); Render();
    }
    async Task ExecuteQuickCommand(SavedQuickCommand saved)
    {
        var command = saved.Command.Trim();
        Commands.ValidateSingle(command);
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0];
        if (verb.Equals("ListPlayers", StringComparison.OrdinalIgnoreCase)) { await RefreshPlayersClicked(); return; }
        if (verb.Equals("GetChat", StringComparison.OrdinalIgnoreCase)) { await ReadCommand("GetChat", true); return; }
        if (verb.Equals("GetGameLog", StringComparison.OrdinalIgnoreCase)) { await ReadCommand("GetGameLog"); return; }
        if (verb.Equals("SaveWorld", StringComparison.OrdinalIgnoreCase) && parts.Length == 1) { await SendSaveWorld(); return; }
        if (verb.Equals("SetTimeOfDay", StringComparison.OrdinalIgnoreCase) && parts.Length == 2) { await SendTimeOfDay(parts[1].Trim()); return; }
        await SendConfirmed(command, $"Comando favorito: {saved.Name}.");
    }
    void RemoveQuickCommandFavorite(SavedQuickCommand saved)
    {
        var index = state.SavedQuickCommands.IndexOf(saved);
        if (index < 0) return;
        state.SavedQuickCommands.RemoveAt(index);
        if (!Persist()) { state.SavedQuickCommands.Insert(index, saved); return; }
        Render();
    }
    Task SendBroadcast(TextBox input)
    {
        var message = input.Text?.Trim() ?? "";
        if (message.Length == 0) { Notify("Escribe el anuncio primero."); return Task.CompletedTask; }
        return SendConfirmed("Broadcast " + message, "Anuncio visible para todos los jugadores del servidor.");
    }
    Control ChatPage()
    {
        var titleIcon = T("💬", 26, "#08d5e9", true); titleIcon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Stack(T("Chat del servidor", 24, "#f3f8ff", true), T("El historial se consulta por RCON cada 10 s mientras la app está conectada.", 13, "#9cb6c8"));
        title.Spacing = 2;
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("40,*"), Margin = new Thickness(0, 0, 0, 8) };
        heading.Children.Add(titleIcon); Grid.SetColumn(title, 1); heading.Children.Add(title);
        var page = new StackPanel { Spacing = 8 };
        page.Children.Add(heading); page.Children.Add(ChatCard());
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }
    Control ChatCard()
    {
        chatRecipientButton = Btn("", () => _ = ChooseChatRecipients());
        chatRecipientButton.Padding = new Thickness(11, 7); chatRecipientButton.Background = B("#102a41"); chatRecipientButton.BorderBrush = B("#214967");
        UpdateChatRecipientLabel();
        var filterButton = Btn("▽  Filtros", () =>
        {
            if (liveChatFilterPanel != null) liveChatFilterPanel.IsVisible = !liveChatFilterPanel.IsVisible;
        }); filterButton.Padding = new Thickness(10, 7);
        var saveButton = Btn("⇩  Guardar", () => _ = SaveChatTranscript()); saveButton.Padding = new Thickness(10, 7);
        var consultButton = AsyncBtn("⟳  Consultar", async () => await ReadCommand("GetChat", true), true); consultButton.Padding = new Thickness(10, 7);
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), VerticalAlignment = VerticalAlignment.Center };
        toolbar.Children.Add(chatRecipientButton);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(filterButton); actions.Children.Add(saveButton); actions.Children.Add(consultButton);
        Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);

        liveChatFilterPanel = new StackPanel { Spacing = 7, IsVisible = false, Margin = new Thickness(12, 0, 12, 8) };
        var filterChoices = new WrapPanel { Orientation = Orientation.Horizontal };
        var filterButtons = new List<(string Key, Button Button)>();
        foreach (var (key, label) in new[] { ("Todos", "Todos"), ("Servidor", "Servidor"), ("Jugador", "Jugadores"), ("Admin", "Admin"), ("Error", "Errores") })
        {
            var choice = Btn(label, () =>
            {
                chatRoleFilter = key;
                foreach (var (filterKey, button) in filterButtons)
                {
                    bool active = filterKey == chatRoleFilter;
                    button.Background = B(active ? "#07576b" : "#0b2639"); button.BorderBrush = B(active ? "#08cde7" : "#244b65");
                }
                RefreshChatDisplay();
            });
            choice.Padding = new Thickness(9, 5);
            choice.Background = B(key == chatRoleFilter ? "#07576b" : "#0b2639");
            choice.BorderBrush = B(key == chatRoleFilter ? "#08cde7" : "#244b65");
            filterButtons.Add((key, choice)); filterChoices.Children.Add(choice);
        }
        chatFilterInput = Input(chatFilterText, "Filtrar por nombre o mensaje…");
        chatFilterInput.MinHeight = 34; chatFilterInput.IsVisible = !string.IsNullOrWhiteSpace(chatFilterText);
        chatFilterInput.TextChanged += (_, _) => { chatFilterText = chatFilterInput.Text?.Trim() ?? ""; RefreshChatDisplay(); };
        liveChatFilterPanel.Children.Add(filterChoices); liveChatFilterPanel.Children.Add(chatFilterInput);

        liveChatPanel = new StackPanel { Spacing = 2, Margin = new Thickness(7, 5) };
        liveChatScroll = new ScrollViewer { Content = liveChatPanel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        RefreshChatDisplay();
        var transcript = new Border
        {
            Child = liveChatScroll, Background = B("#031521"), BorderBrush = B("#123e50"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), MinHeight = 300
        };

        var input = Input(chatDraft, "Mensaje al servidor…"); input.IsEnabled = IsConnected; input.AcceptsReturn = false;
        input.Background = B("#0b2538"); input.BorderBrush = B("#08b9d5"); input.CornerRadius = new CornerRadius(9); input.Padding = new Thickness(10, 9); input.MinHeight = 44;
        chatMessageInput = input; UpdateChatRecipientLabel();
        input.TextChanged += (_, _) => chatDraft = input.Text ?? "";
        input.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await SendChatMessage(input.Text ?? "", input);
        };
        var composer = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,42,54"), Margin = new Thickness(10, 8) };
        var messageIcon = T("💬", 18, "#9cb6c8"); messageIcon.HorizontalAlignment = HorizontalAlignment.Center; Grid.SetColumn(messageIcon, 0); composer.Children.Add(messageIcon);
        Grid.SetColumn(input, 1); composer.Children.Add(input);
        var emoji = Btn("☺", ShowChatEmojiPicker); emoji.Padding = new Thickness(8, 5); Grid.SetColumn(emoji, 2); composer.Children.Add(emoji);
        var send = AsyncBtn("➤", () => SendChatMessage(input.Text ?? "", input), true, true); send.Padding = new Thickness(9, 5); send.FontSize = 20;
        send.Background = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative), GradientStops = [new GradientStop(Color.Parse("#00cce8"), 0), new GradientStop(Color.Parse("#007b98"), 1)] };
        send.BorderBrush = B("#00b8d7"); Grid.SetColumn(send, 3); composer.Children.Add(send);
        var footer = new Border { Child = composer, Background = B("#071c2a"), BorderBrush = B("#08b9d5"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Margin = new Thickness(10) };

        liveChatStatus = T("", 11, "#7fd8e6"); liveChatStatus.IsVisible = false; liveChatStatus.Margin = new Thickness(13, 5, 13, 0);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), Margin = new Thickness(0) };
        var top = new Border { Child = toolbar, Padding = new Thickness(11, 8, 6, 0), Background = B("#092338"), BorderBrush = B("#15435a"), BorderThickness = new Thickness(0, 0, 0, 1) };
        body.Children.Add(top);
        Grid.SetRow(liveChatFilterPanel, 1); body.Children.Add(liveChatFilterPanel);
        Grid.SetRow(liveChatStatus, 2); body.Children.Add(liveChatStatus);
        Grid.SetRow(transcript, 3); transcript.Margin = new Thickness(10, 9, 10, 0); body.Children.Add(transcript);
        Grid.SetRow(footer, 4); body.Children.Add(footer);
        var frame = new Border { Child = body, Background = B("#041724"), BorderBrush = B("#0b9fbb"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), ClipToBounds = true };
        frame.Height = 500; frame.MinHeight = 340; return frame;
    }
    Control PlayersCard()
    {
        var filter = Input(playerQuery, "Buscar nombre o ID exacto…");
        var list = new ListBox { ItemsSource = FilterPlayers().ToArray(), SelectedItem = SelectedPlayer, MinHeight = 70, MaxHeight = section == "Consola" ? 160 : 330, Background = Brushes.Transparent, FontSize = 12 };
        livePlayers = list;
        filter.TextChanged += (_, _) =>
        {
            playerQuery = filter.Text?.Trim() ?? "";
            list.ItemsSource = FilterPlayers().ToArray();
        };
        list.SelectionChanged += (_, _) => { if (!updatingPlayers && list.SelectedItem is OnlinePlayer p) selectedAccount = p.AccountId; };
        var body = Stack(filter, list); body.Margin = new Thickness(12);
        var buttons = Row(AsyncBtn("Kick", () => PlayerAction("KickPlayer"), true), AsyncBtn("Ban", () => PlayerAction("BanPlayer"), true, danger: true), Btn("Abrir perfil", OpenSelectedAccountProfile), AsyncBtn("Verificar ID", VerifySelectedPlayer, true), Btn("Entregar ítem", () => Navigate("Entregar ítem"))); buttons.Margin = new Thickness(12, 0);
        var card = Card("♙  Jugadores online", body, buttons, AsyncBtn("⟳", RefreshPlayersClicked, true)); card.MinHeight = 260; return card;
    }
    IEnumerable<OnlinePlayer> FilterPlayers() => players.Where(p => p.Name.Contains(playerQuery, StringComparison.OrdinalIgnoreCase) || p.AccountId == playerQuery || p.CharacterId?.ToString() == playerQuery);
    Task PlayerAction(string action)
    {
        var player = SelectedPlayer;
        if (player == null) { Notify("Selecciona un jugador online."); return Task.CompletedTask; }
        return SendConfirmed(Commands.AccountAction(action, player), $"Jugador: {player.Name}\nID de cuenta (Steam/EOS): {player.AccountId}\nAcción: {action}", player with { });
    }
    Control StatusCard()
    {
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,105"), Margin = new Thickness(14) };
        liveCount = T("Jugadores: " + (IsConnected && playersUpdated != null ? players.Count.ToString() : "—"), 13, muted);
        body.Children.Add(Stack(T("Mapa / tiempo: no consultados", 12, muted), liveCount, T("Edición: " + (connectedProfile?.Edition ?? state.Selected?.Edition ?? "—"), 13), T(IsConnected ? "RCON: autenticado" : "RCON: desconectado", 13, IsConnected ? "#35cf64" : "#d7a153"), T(IsConnected ? "Consulta de jugadores cada 10 s" : "Sin datos reales", 11, muted)));
        var illustration = Stack(Pic("dino-island", 128), T("Ilustración de dinosaurios", 10, muted)); illustration.Spacing = 3; Grid.SetColumn(illustration, 1); body.Children.Add(illustration);
        return Card("⌁  Estado del servidor", body);
    }
    Control AdminPage()
    {
        var announce = Input(placeholder: "Anuncio para todos los jugadores"); announce.AcceptsReturn = false;
        return Page("Administración del servidor", "Todas las acciones de escritura requieren confirmar el servidor y el comando exacto.",
            Box(Stack(T("Acciones rápidas", 18, bold: true), Row(AsyncBtn("Guardar mundo", SendSaveWorld, true), AsyncBtn("Listar jugadores", RefreshPlayersClicked, true), AsyncBtn("Consultar chat", () => ReadCommand("GetChat", true), true), AsyncBtn("Consultar registro", () => ReadCommand("GetGameLog"), true), AsyncBtn("Cerrar servidor", () => SendConfirmed("DoExit", "Cierra el servidor. No se promete un reinicio automático ni un guardado previo."), true, danger: true)), SaveStatusView())),
            Box(Stack(T("Enviar anuncio a todos", 18, bold: true), announce, AsyncBtn("➤ Broadcast", () => SendConfirmed("Broadcast " + announce.Text?.Trim(), "Anuncio visible para todos los jugadores del servidor."), true))));
    }
    async void EditProfile(ServerProfile? original)
    {
        if (!MayEditProfiles()) return;
        var id = original?.Id ?? Guid.NewGuid().ToString("N");
        var name = Input(original?.Name ?? "", "Nombre del servidor");
        var chatName = Input(original?.ChatName ?? "", "Ej. Alexi (vacío: usuario de Windows)");
        var host = Input(original?.Host ?? "", "Hostname o IP");
        var port = Input((original?.Port ?? 27020).ToString());
        var password = Input(placeholder: "Contraseña RCON"); password.PasswordChar = '●';
        var remember = new CheckBox { Content = "Recordar contraseña en este equipo (Windows DPAPI)", IsChecked = original?.RememberPassword == true };
        var edition = new ComboBox { ItemsSource = new[] { "ASE", "ASA" }, SelectedItem = original?.Edition ?? "ASE", HorizontalAlignment = HorizontalAlignment.Stretch };
        var error = T("", 13, "#ed4153");
        try { password.Text = passwords.GetValueOrDefault(id) ?? (original?.RememberPassword == true ? secrets.Read(id) : ""); }
        catch { error.Text = "No se pudo descifrar la clave guardada. Introduce una nueva o pulsa Olvidar."; }
        var dialog = Dialog("Perfil y credenciales RCON", 590, 720);
        void Forget()
        {
            try
            {
                secrets.Delete(id); passwords.Remove(id); password.Text = "";
                if (original != null) { original.RememberPassword = false; Persist(); }
                error.Text = "Contraseña olvidada en este equipo.";
            }
            catch { error.Text = "No se pudo borrar el secreto protegido. Vuelve a intentarlo."; }
        }
        remember.IsCheckedChanged += (_, _) => { if (remember.IsChecked != true) Forget(); };
        var save = Btn("Guardar perfil", () =>
        {
            if (!int.TryParse(port.Text, out var number)) { error.Text = "Escribe un puerto numérico."; return; }
            var p = new ServerProfile { Id = id, Name = name.Text?.Trim() ?? "", ChatName = chatName.Text?.Trim() ?? "", Host = host.Text?.Trim() ?? "", Port = number, Edition = edition.SelectedItem?.ToString() ?? "ASE", RememberPassword = remember.IsChecked == true && !string.IsNullOrEmpty(password.Text), WorldName = original?.WorldName ?? "", KnownWorlds = original?.KnownWorlds?.ToList() ?? [] };
            var validation = Settings.Validate(p); if (validation != null) { error.Text = validation; return; }
            if (p.Host.Any(char.IsWhiteSpace) || p.Host.Contains('/') || p.Host.Length > 253) { error.Text = "Introduce solo host/IP, sin protocolo ni espacios."; return; }
            try { if (p.RememberPassword) secrets.Save(id, password.Text!); else secrets.Delete(id); }
            catch { error.Text = "No se pudo actualizar la clave protegida. Perfil no guardado."; return; }
            var old = state.Profiles.ToList(); var oldId = state.SelectedId;
            var index = state.Profiles.FindIndex(x => x.Id == p.Id); if (index < 0) state.Profiles.Add(p); else state.Profiles[index] = p;
            state.SelectedId = p.Id;
            if (!Persist()) { state.Profiles = old; state.SelectedId = oldId; error.Text = "No se pudo guardar el perfil."; return; }
            passwords[id] = password.Text ?? ""; password.Text = "";
            dialog.Close(); Notify("Perfil guardado. Pulsa Conectar para abrir RCON; guardar no conecta."); Render();
        }, true);
        dialog.Content = new Border { Padding = new Thickness(24), Child = new ScrollViewer { Content = Stack(T("Nombre del perfil"), name, T("Nombre que aparecerá como remitente"), chatName, T("ARK etiqueta los mensajes RCON como SERVER; la app agrega este nombre. Si lo dejas vacío, usa el usuario de Windows.", 12, muted), T("Edición"), edition, T("Dirección RCON"), host, T("Puerto TCP RCON"), port, T("Contraseña RCON"), password, remember,
            T("RCON no cifra el tráfico. Utiliza una red de confianza o VPN; DPAPI solo protege la clave guardada en disco.", 12, muted), error, Row(save, Btn("Olvidar clave", () => { Forget(); remember.IsChecked = false; }), Btn("Cancelar", () => dialog.Close()))) } };
        try { await dialog.ShowDialog(this); }
        finally { password.Text = ""; }
    }
}
