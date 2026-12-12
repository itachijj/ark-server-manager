using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Globalization;

namespace ArkManager;

public partial class MainWindow
{
    DispatcherTimer toolsScheduler = null!;
    bool scheduledNoticeInFlight;

    string ToolsProfileId => connectedProfile?.Id ?? state.SelectedId;
    ServerToolsData CurrentToolsData()
    {
        if (!state.ServerTools.TryGetValue(ToolsProfileId, out var data))
            state.ServerTools[ToolsProfileId] = data = new ServerToolsData();
        return data;
    }

    async Task SendJoinWelcome(IReadOnlyCollection<OnlinePlayer> joined)
    {
        if (joined.Count == 0 || !IsConnected) return;
        var settings = CurrentToolsData().JoinWelcome;
        if (!settings.Enabled) return;
        var template = settings.Message;
        var destination = settings.Destination;
        var chatName = connectedProfile?.ChatName.Trim() ?? "";
        var generation = sessionGeneration;
        bool wasBusy = networkBusy;
        networkBusy = true; UpdateButtons();
        try
        {
            foreach (var player in joined)
            {
                if (generation != sessionGeneration || !IsConnected) return;
                if (!players.Any(current => current.AccountId == player.AccountId && current.Name == player.Name)) continue;
                var message = template.Replace("{nombre}", player.Name, StringComparison.OrdinalIgnoreCase);
                var outgoing = chatName.Length > 0 ? chatName + ": " + message : message;
                if (outgoing.Length > 240)
                { Alert("Bienvenida omitida para " + player.Name + ": el texto con su nombre supera 240 caracteres."); continue; }
                string command;
                if (destination == "global") command = "ServerChat " + outgoing;
                else
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(player.AccountId, "^[A-Za-z0-9]{1,64}$"))
                    { Alert("No se pudo enviar la bienvenida privada: ID de cuenta inválido para " + player.Name + "."); continue; }
                    command = "ServerChatTo \"" + player.AccountId + "\" " + outgoing;
                }
                try { Commands.ValidateSingle(command); }
                catch (ArgumentException ex) { Alert("Bienvenida omitida para " + player.Name + ": " + ex.Message); continue; }
                Log("> Bienvenida automática a " + player.Name + ": " + command);
                var reply = await Query(command, player.Name);
                if (generation != sessionGeneration) return;
                Log("Respuesta RCON (bienvenida): " + (string.IsNullOrWhiteSpace(reply.Text)
                    ? "[vacía; el jugador debe confirmar que recibió el mensaje]" : reply.Text));
            }
        }
        finally
        {
            if (generation == sessionGeneration) { networkBusy = wasBusy; UpdateLive(); }
        }
    }

    void InitializeToolsScheduler()
    {
        toolsScheduler = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        toolsScheduler.Tick += async (_, _) => await ProcessScheduledNotice();
        toolsScheduler.Start();
    }

    async Task ProcessScheduledNotice()
    {
        if (scheduledNoticeInFlight) return;
        var data = CurrentToolsData();
        var now = DateTimeOffset.Now;
        var notice = data.Notices.Where(n => n.Active).OrderBy(n => n.NextRunAt).FirstOrDefault(n => n.NextRunAt <= now);
        if (notice == null) return;

        // A missed notice is recorded and never replayed after a long disconnect or app shutdown.
        if (now - notice.NextRunAt > TimeSpan.FromMinutes(1))
        {
            FinishNoticeOccurrence(notice, now, "Omitido: venció sin conexión RCON; no se reintentará.");
            Notify("Un aviso programado venció sin RCON y no se reenvió.");
            return;
        }
        if (!IsConnected)
        {
            FinishNoticeOccurrence(notice, now, "Omitido: RCON no estaba conectado al llegar la hora.");
            Notify("Aviso omitido porque RCON estaba desconectado; no se reintentará.");
            return;
        }
        if (!CanSend) return;

        string chatName = connectedProfile?.ChatName.Trim() ?? "";
        string outgoing = chatName.Length > 0 ? chatName + ": " + notice.Message : notice.Message;
        string command = "ServerChat " + outgoing;
        try { Commands.ValidateSingle(command); }
        catch (ArgumentException ex)
        {
            FinishNoticeOccurrence(notice, now, "No enviado: " + ex.Message);
            Notify("Aviso programado inválido; no se envió.");
            return;
        }

        bool wasActive = notice.Active; string previousStatus = notice.Status;
        notice.Active = false; notice.Status = "Intentando envío; no se repetirá automáticamente.";
        if (!Persist())
        {
            notice.Active = wasActive; notice.Status = previousStatus;
            Notify("No se pudo registrar el aviso antes del envío; se canceló para evitar duplicados.");
            return;
        }
        scheduledNoticeInFlight = true;
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try
        {
            Log("> Aviso programado: " + command);
            var reply = await Query(command, "Todos");
            if (generation != sessionGeneration) return;
            Log("Respuesta RCON (aviso programado): " + (string.IsNullOrWhiteSpace(reply.Text)
                ? "[vacía; comprueba el mensaje dentro del juego]" : reply.Text));
            FinishNoticeOccurrence(notice, DateTimeOffset.Now,
                reply.ExplicitBoundary ? "RCON respondió; verifica el mensaje en el juego." : "Enviado a RCON; respuesta sin confirmación final.");
            Notify("Se procesó un aviso programado. Comprueba el chat del juego.");
        }
        catch (Exception ex)
        {
            if (generation == sessionGeneration)
            {
                FinishNoticeOccurrence(notice, DateTimeOffset.Now, "Resultado desconocido; no se reintentará.");
                ConnectionFailed(ex);
            }
        }
        finally
        {
            scheduledNoticeInFlight = false;
            if (generation == sessionGeneration) { networkBusy = false; UpdateLive(); }
        }
    }

    void FinishNoticeOccurrence(ScheduledServerNotice notice, DateTimeOffset at, string result)
    {
        notice.LastRunAt = at;
        if (notice.Repeat == "once")
        {
            notice.Active = false;
            notice.Status = result;
        }
        else
        {
            var next = notice.NextRunAt;
            do { next = notice.Repeat == "daily" ? next.AddDays(1) : next.AddDays(7); }
            while (next <= at);
            notice.NextRunAt = next;
            notice.Active = true;
            notice.Status = result + " Próxima: " + next.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        }
        Persist();
    }

    Control ToolsPage()
    {
        var tabRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 8 };
        var body = new StackPanel { Spacing = 12 };
        var tabs = new Button[3];
        string activeTab = "notices";

        Control Labeled(string label, Control input)
        {
            var stack = new StackPanel { Spacing = 5 };
            stack.Children.Add(T(label, 12, muted)); stack.Children.Add(input); return stack;
        }
        Border ToolCard(string title, string subtitle, params Control[] contents)
        {
            var stack = Stack(T(title, 17, bold: true), T(subtitle, 12, muted));
            foreach (var control in contents) stack.Children.Add(control);
            return Box(stack);
        }
        void SetTab(string name)
        {
            activeTab = name;
            for (int i = 0; i < tabs.Length; i++)
            {
                bool selected = new[] { "notices", "welcome", "notes" }[i] == name;
                tabs[i].Background = selected ? AccentGradient() : B(field);
                tabs[i].BorderBrush = B(selected ? state.Accent : line);
            }
            body.Children.Clear();
            body.Children.Add(name switch
            {
                "welcome" => BuildWelcomeTab(),
                "notes" => BuildNotesTab(),
                _ => BuildNoticesTab()
            });
        }

        tabs[0] = Btn("◷  Avisos programados", () => SetTab("notices"));
        tabs[1] = Btn("♙  Bienvenida al conectarse", () => SetTab("welcome"));
        tabs[2] = Btn("▤  Notas del servidor", () => SetTab("notes"));
        for (int i = 0; i < tabs.Length; i++) { tabs[i].HorizontalAlignment = HorizontalAlignment.Stretch; Grid.SetColumn(tabs[i], i); tabRow.Children.Add(tabs[i]); }

        Control BuildNoticesTab()
        {
            var current = CurrentToolsData();
            var message = new TextBox { Watermark = "Escribe el aviso para el chat global…", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 82, MaxLength = 240, Background = B(field), Foreground = B(text), BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Avalonia.Thickness(10) };
            var schedule = new TextBox { Text = DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Watermark = "AAAA-MM-DD HH:mm", Background = B(field), Foreground = B(text), BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Avalonia.Thickness(10) };
            var repeat = new ComboBox { ItemsSource = new[] { "Una vez", "Diariamente", "Semanalmente" }, SelectedIndex = 0, Background = B(field), Foreground = B(text), BorderBrush = B(line) };
            var authorize = new CheckBox { Content = "Autorizar envío automático a la hora indicada (la app debe seguir abierta y conectada).", Foreground = B(text), IsChecked = false };
            var editingId = "";
            var formStatus = T("Los avisos se guardan por servidor. Si vencen sin conexión, no se reenvían después.", 12, muted);
            var list = new StackPanel { Spacing = 8 };

            async Task<bool> ConfirmSchedule(string command, DateTimeOffset at)
            {
                var dialog = Dialog("Confirmar aviso programado", 650, 390);
                var check = new CheckBox { Content = "Confirmo el servidor, el texto y el horario. Autorizo este envío automático.", Foreground = B(text) };
                var save = Btn("Guardar y autorizar", () => dialog.Close(true), true); save.IsEnabled = false;
                check.IsCheckedChanged += (_, _) => save.IsEnabled = check.IsChecked == true;
                dialog.Content = new Border { Padding = new Avalonia.Thickness(22), Child = Stack(
                    T("Programación para " + (connectedProfile?.Name ?? state.Selected?.Name ?? "servidor actual"), 18, bold: true),
                    T((connectedProfile?.Edition ?? state.Selected?.Edition ?? "ARK") + " · " + (connectedProfile?.Host ?? state.Selected?.Host ?? "sin conectar"), 13, state.Accent),
                    T("Fecha local: " + at.ToLocalTime().ToString("f", CultureInfo.CurrentCulture), 13, muted),
                    T("Comando que se ejecutará una vez llegado el horario:", 13, muted),
                    new TextBox { Text = command, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 75, FontFamily = new FontFamily("Consolas") },
                    T("Solo se ejecutará si ITA Dino Manager está abierta y conectada al perfil correspondiente. Si se pierde la ventana de envío, no se reintentará.", 12, muted),
                    check, Row(save, Btn("Cancelar", () => dialog.Close(false)))) };
                return await dialog.ShowDialog<bool>(this);
            }

            async Task SaveNotice()
            {
                var textValue = message.Text?.Trim() ?? "";
                if (textValue.Length is 0 or > 240) { formStatus.Text = "Escribe un mensaje de 1 a 240 caracteres."; return; }
                if (!DateTime.TryParseExact(schedule.Text?.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var localTime))
                { formStatus.Text = "Usa fecha y hora local con formato AAAA-MM-DD HH:mm."; return; }
                var at = new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Local));
                if (at <= DateTimeOffset.Now) { formStatus.Text = "Elige una fecha y hora futura."; return; }
                string repeatKey = repeat.SelectedIndex switch { 1 => "daily", 2 => "weekly", _ => "once" };
                var command = "ServerChat " + ((connectedProfile?.ChatName.Trim() is { Length: > 0 } chatName) ? chatName + ": " : "") + textValue;
                try { Commands.ValidateSingle(command); }
                catch (ArgumentException ex) { formStatus.Text = ex.Message; return; }
                bool activate = authorize.IsChecked == true;
                if (activate && !await ConfirmSchedule(command, at)) return;

                var found = current.Notices.FirstOrDefault(n => n.Id == editingId);
                if (found == null)
                {
                    current.Notices.Add(new ScheduledServerNotice { Message = textValue, NextRunAt = at, Repeat = repeatKey, Active = activate, Status = activate ? "Autorizado; pendiente" : "Guardado pausado" });
                }
                else
                {
                    found.Message = textValue; found.NextRunAt = at; found.Repeat = repeatKey;
                    found.Active = activate; found.LastRunAt = null; found.Status = activate ? "Autorizado; pendiente" : "Guardado pausado";
                }
                if (!Persist()) { formStatus.Text = "No se guardó el aviso; revisa el acceso a ajustes."; return; }
                editingId = ""; message.Text = ""; authorize.IsChecked = false;
                schedule.Text = DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); repeat.SelectedIndex = 0;
                formStatus.Text = activate ? "Aviso guardado y autorizado." : "Aviso guardado pausado; actívalo cuando quieras.";
                RenderNotices();
            }

            void RenderNotices()
            {
                list.Children.Clear();
                var notices = current.Notices.OrderBy(n => n.NextRunAt).ToArray();
                if (notices.Length == 0) list.Children.Add(T("No hay avisos guardados para este servidor.", 13, muted));
                foreach (var notice in notices)
                {
                    var statusColor = notice.Active ? "#25c866" : "#ffb548";
                    var card = Box(Stack(T(notice.Message, 14, bold: true),
                        T(notice.NextRunAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture) + " · " + (notice.Repeat switch { "daily" => "Diario", "weekly" => "Semanal", _ => "Una vez" }), 12, muted),
                        T((notice.Active ? "Activo · " : "Pausado · ") + notice.Status, 11, statusColor),
                        Row(Btn("Editar", () => { editingId = notice.Id; message.Text = notice.Message; schedule.Text = notice.NextRunAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); repeat.SelectedIndex = notice.Repeat switch { "daily" => 1, "weekly" => 2, _ => 0 }; authorize.IsChecked = false; formStatus.Text = "Al editar un aviso activo, tendrás que volver a autorizarlo."; }),
                            Btn(notice.Active ? "Pausar" : "Activar", async () =>
                            {
                                if (!notice.Active)
                                {
                                    if (notice.NextRunAt <= DateTimeOffset.Now) { Notify("Ese horario ya venció. Edítalo con una fecha futura para activarlo."); return; }
                                    var cmd = "ServerChat " + ((connectedProfile?.ChatName.Trim() is { Length: > 0 } nick) ? nick + ": " : "") + notice.Message;
                                    if (!await ConfirmSchedule(cmd, notice.NextRunAt)) return;
                                }
                                notice.Active = !notice.Active; notice.Status = notice.Active ? "Autorizado; pendiente" : "Pausado por el usuario";
                                Persist(); RenderNotices();
                            }, primary: !notice.Active),
                            Btn("Borrar", () => { current.Notices.Remove(notice); Persist(); RenderNotices(); }, danger: true))));
                    list.Children.Add(card);
                }
            }

            var form = ToolCard("Nuevo aviso", "Escribe el texto y el horario de este servidor.",
                Labeled("Mensaje · máximo 240 caracteres", message), Labeled("Fecha y hora local · AAAA-MM-DD HH:mm", schedule),
                Labeled("Frecuencia", repeat), authorize, Row(Btn("Guardar aviso", () => _ = SaveNotice(), true), Btn("Limpiar formulario", () => { editingId = ""; message.Text = ""; authorize.IsChecked = false; })), formStatus);
            var listCard = ToolCard("Avisos guardados", "Pausa, edita o borra una programación.", list);
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
            Grid.SetColumn(listCard, 2); layout.Children.Add(form); layout.Children.Add(listCard);
            RenderNotices(); return layout;
        }

        Control BuildWelcomeTab()
        {
            var current = CurrentToolsData();
            var settings = current.JoinWelcome;
            var enabled = new CheckBox { Content = "Activar bienvenida automática para quienes entren después de conectarse RCON.", IsChecked = settings.Enabled, Foreground = B(text) };
            var message = new TextBox { Text = settings.Message, Watermark = "¡Bienvenido, {nombre}!", MaxLength = 240, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 78, Background = B(field), Foreground = B(text), BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Avalonia.Thickness(10) };
            var destination = new ComboBox { ItemsSource = new[] { "Mensaje privado al jugador", "Mensaje en chat global" }, SelectedIndex = settings.Destination == "global" ? 1 : 0, Background = B(field), Foreground = B(text), BorderBrush = B(line) };
            var status = T(settings.Enabled ? "Bienvenida automática activada para este servidor." : "Está desactivada. No se enviarán mensajes hasta que la actives y autorices.", 12, settings.Enabled ? "#25c866" : muted);
            var preview = T("Vista previa: ¡Bienvenido, Jugador!", 13, state.Accent, true);

            string BuildOutgoing(string sampleName)
            {
                var chatName = connectedProfile?.ChatName.Trim() ?? state.Selected?.ChatName.Trim() ?? "";
                var textValue = (message.Text?.Trim() ?? "").Replace("{nombre}", sampleName, StringComparison.OrdinalIgnoreCase);
                return chatName.Length > 0 ? chatName + ": " + textValue : textValue;
            }
            string BuildCommand(string sampleName) => destination.SelectedIndex == 1
                ? "ServerChat " + BuildOutgoing(sampleName)
                : "ServerChatTo \"76561198000000000\" " + BuildOutgoing(sampleName);
            void UpdatePreview()
            {
                try { preview.Text = "Vista previa · " + (destination.SelectedIndex == 1 ? "chat global: " : "privado para Alex: ") + BuildOutgoing("Alex"); }
                catch { preview.Text = "Vista previa no disponible."; }
            }
            message.TextChanged += (_, _) => UpdatePreview();
            destination.SelectionChanged += (_, _) => UpdatePreview();

            async Task<bool> ConfirmWelcome(string sampleCommand)
            {
                var dialog = Dialog("Autorizar bienvenida automática", 650, 380);
                var check = new CheckBox { Content = "Autorizo enviar este mensaje automáticamente cada vez que se detecte una nueva conexión.", Foreground = B(text) };
                var approve = Btn("Guardar y activar", () => dialog.Close(true), true); approve.IsEnabled = false;
                check.IsCheckedChanged += (_, _) => approve.IsEnabled = check.IsChecked == true;
                dialog.Content = new Border { Padding = new Avalonia.Thickness(22), Child = Stack(
                    T("Bienvenida para " + (connectedProfile?.Name ?? state.Selected?.Name ?? "servidor actual"), 18, bold: true),
                    T("Destino: " + (destination.SelectedIndex == 1 ? "chat global" : "mensaje privado al jugador que entra"), 13, state.Accent),
                    T("Ejemplo de lo que enviará la app:", 13, muted),
                    new TextBox { Text = sampleCommand, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 72, FontFamily = new FontFamily("Consolas") },
                    T("Se activa solo después de aceptar aquí. La app detecta nuevas entradas mediante consultas RCON periódicas; no enviará bienvenida a quienes ya estaban conectados al iniciar la sesión.", 12, muted),
                    check, Row(approve, Btn("Cancelar", () => dialog.Close(false)))) };
                return await dialog.ShowDialog<bool>(this);
            }

            async Task SaveWelcome()
            {
                var textValue = message.Text?.Trim() ?? "";
                if (textValue.Length is 0 or > 240) { status.Text = "Escribe un mensaje de 1 a 240 caracteres."; return; }
                if (textValue.Contains('{') && !textValue.Contains("{nombre}", StringComparison.OrdinalIgnoreCase))
                { status.Text = "El único marcador disponible es {nombre}."; return; }
                string destinationKey = destination.SelectedIndex == 1 ? "global" : "private";
                bool enable = enabled.IsChecked == true;
                string sampleCommand;
                try { sampleCommand = BuildCommand("Jugador"); Commands.ValidateSingle(sampleCommand); }
                catch (ArgumentException ex) { status.Text = "Mensaje inválido: " + ex.Message; return; }
                if (enable && !await ConfirmWelcome(BuildOutgoing("Jugador"))) return;

                var oldEnabled = settings.Enabled; var oldMessage = settings.Message; var oldDestination = settings.Destination;
                settings.Enabled = enable; settings.Message = textValue; settings.Destination = destinationKey;
                if (!Persist())
                {
                    settings.Enabled = oldEnabled; settings.Message = oldMessage; settings.Destination = oldDestination;
                    status.Text = "No se guardaron los cambios; revisa el acceso a ajustes."; return;
                }
                status.Text = enable ? "Bienvenida activada y guardada para este servidor." : "Bienvenida desactivada y guardada.";
                status.Foreground = B(enable ? "#25c866" : muted);
                Notify(status.Text); UpdatePreview();
            }

            var form = ToolCard("Configurar bienvenida", "Se envía cuando RCON detecta a una persona nueva después de tomar la lista inicial.",
                Labeled("Mensaje · usa {nombre} para insertar el nombre del jugador", message),
                Labeled("Destino", destination), enabled, preview,
                Row(Btn("Guardar bienvenida", () => _ = SaveWelcome(), true), Btn("Desactivar", () => { enabled.IsChecked = false; _ = SaveWelcome(); }, danger: true)), status);
            var info = ToolCard("Cómo funciona", "La lista de jugadores se consulta aproximadamente cada 10 segundos.",
                T("• La bienvenida se dirige al jugador nuevo por privado de forma predeterminada. También puedes elegir el chat global.", 13, muted),
                T("• No se manda a quienes ya estaban conectados cuando abriste la sesión RCON.", 13, muted),
                T("• Si RCON está desconectado o falla el envío, no se reintenta automáticamente.", 13, muted),
                T("• La configuración queda separada por perfil de servidor.", 13, muted));
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
            Grid.SetColumn(info, 2); layout.Children.Add(form); layout.Children.Add(info);
            UpdatePreview(); return layout;
        }
        Control BuildNotesTab()
        {
            var current = CurrentToolsData();
            var title = new TextBox { Watermark = "Ejemplo: horario del evento", MaxLength = 80, Background = B(field), Foreground = B(text), BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Avalonia.Thickness(10) };
            var content = new TextBox { Watermark = "Recordatorio privado para este servidor…", MaxLength = 2000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 170, Background = B(field), Foreground = B(text), BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Avalonia.Thickness(10) };
            var editingId = "";
            var status = T("Las notas son locales y no se envían por RCON.", 12, muted);
            var list = new StackPanel { Spacing = 8 };
            void RenderNotes()
            {
                list.Children.Clear();
                var notes = current.Notes.OrderByDescending(n => n.UpdatedAt).ToArray();
                if (notes.Length == 0) list.Children.Add(T("No hay notas guardadas para este servidor.", 13, muted));
                foreach (var note in notes)
                {
                    list.Children.Add(Box(Stack(T(note.Title, 15, bold: true), T(note.Body, 13, muted),
                        T("Actualizada: " + note.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), 11, muted),
                        Row(Btn("Editar", () => { editingId = note.Id; title.Text = note.Title; content.Text = note.Body; status.Text = "Editando nota."; }),
                            Btn("Borrar", () => { current.Notes.Remove(note); Persist(); RenderNotes(); status.Text = "Nota borrada."; }, danger: true)))));
                }
            }
            var form = ToolCard("Crear nota", "Recordatorio privado, guardado por perfil de servidor.",
                Labeled("Título", title), Labeled("Contenido", content),
                Row(Btn("Guardar nota", () =>
                {
                    var titleValue = title.Text?.Trim() ?? ""; var bodyValue = content.Text?.Trim() ?? "";
                    if (titleValue.Length is 0 or > 80 || bodyValue.Length is 0 or > 2000) { status.Text = "Completa el título y el contenido (máximo 80 y 2000 caracteres)."; return; }
                    var note = current.Notes.FirstOrDefault(n => n.Id == editingId);
                    if (note == null) current.Notes.Add(new ServerNote { Title = titleValue, Body = bodyValue });
                    else { note.Title = titleValue; note.Body = bodyValue; note.UpdatedAt = DateTimeOffset.Now; }
                    if (!Persist()) { status.Text = "No se guardó la nota."; return; }
                    editingId = ""; title.Text = ""; content.Text = ""; status.Text = "Nota guardada en este equipo."; RenderNotes();
                }, true), Btn("Limpiar", () => { editingId = ""; title.Text = ""; content.Text = ""; status.Text = "Edición cancelada."; })), status);
            var listCard = ToolCard("Notas guardadas", "Servidor: " + (connectedProfile?.Name ?? state.Selected?.Name ?? "perfil actual"), list);
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
            Grid.SetColumn(listCard, 2); layout.Children.Add(form); layout.Children.Add(listCard);
            RenderNotes(); return layout;
        }

        var banner = Box(Stack(T("RCON real solo cuando tú lo autorizas", 14, state.Accent, true),
            T("Avisos programados y bienvenidas automáticas requieren autorización. Las bienvenidas dependen de detectar nuevas conexiones RCON. Las notas permanecen en este equipo.", 12, muted)));
        var page = Page("Herramientas del servidor", "Programa avisos, configura mensajes de bienvenida y guarda notas por servidor.", banner, tabRow, body);
        SetTab(activeTab);
        return page;
    }
}
