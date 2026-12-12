using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ArkManager;

public sealed record CreatureCommandEntry
{
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string Map { get; init; } = "";
    public string EntityId { get; init; } = "";
    public string Blueprint { get; init; } = "";
    public override string ToString() => $"{Name}  ·  {Map}  ·  {Category}";
}

sealed class CreatureCommandCatalog
{
    public string Source { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public List<CreatureCommandEntry> Items { get; set; } = [];

    public static CreatureCommandCatalog Load()
    {
        using var stream = typeof(CreatureCommandCatalog).Assembly.GetManifestResourceStream("ArkManager.creatures.json")
            ?? throw new InvalidOperationException("Falta el catálogo local de criaturas.");
        var catalog = JsonSerializer.Deserialize<CreatureCommandCatalog>(stream)
            ?? throw new FormatException("El catálogo de criaturas está vacío.");
        if (catalog.Items.Count == 0 || catalog.Items.Any(item =>
            !System.Text.RegularExpressions.Regex.IsMatch(item.EntityId, @"^[A-Za-z0-9_]{1,128}$")
            || !System.Text.RegularExpressions.Regex.IsMatch(item.Blueprint, @"^Blueprint'/Game/[A-Za-z0-9_./-]+\.[A-Za-z0-9_]+'$")))
            throw new FormatException("El catálogo contiene un ID o Blueprint inválido.");
        return catalog;
    }
}

public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)]
    struct TeleportInput { public uint Type; public TeleportInputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    struct TeleportInputUnion { [FieldOffset(0)] public TeleportKeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)]
    struct TeleportKeyboardInput { public ushort VirtualKey; public ushort ScanCode; public uint Flags; public uint Time; public IntPtr ExtraInfo; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, TeleportInput[] inputs, int size);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    static void SendTeleportKey(ushort virtualKey)
    {
        var inputs = new[]
        {
            new TeleportInput { Type = 1, Data = new TeleportInputUnion { Keyboard = new TeleportKeyboardInput { VirtualKey = virtualKey } } },
            new TeleportInput { Type = 1, Data = new TeleportInputUnion { Keyboard = new TeleportKeyboardInput { VirtualKey = virtualKey, Flags = 0x0002 } } }
        };
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<TeleportInput>()) != inputs.Length)
            throw new InvalidOperationException("Windows no aceptó el teclado para la ventana de ARK.");
    }

    static void SendTeleportText(string value)
    {
        var inputs = new List<TeleportInput>(value.Length * 2);
        foreach (char character in value)
        {
            inputs.Add(new TeleportInput { Type = 1, Data = new TeleportInputUnion { Keyboard = new TeleportKeyboardInput { ScanCode = character, Flags = 0x0004 } } });
            inputs.Add(new TeleportInput { Type = 1, Data = new TeleportInputUnion { Keyboard = new TeleportKeyboardInput { ScanCode = character, Flags = 0x0004 | 0x0002 } } });
        }
        if (inputs.Count > 0 && SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<TeleportInput>()) != inputs.Count)
            throw new InvalidOperationException("Windows no aceptó el comando para la ventana de ARK.");
    }

    static IntPtr FindArkGameWindow()
    {
        foreach (var name in new[] { "ArkAscended", "ShooterGame" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try { if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle; }
                    catch (InvalidOperationException) { }
                }
            }
        }
        return IntPtr.Zero;
    }

    CreatureCommandCatalog? creatureCommandCatalog;
    readonly HashSet<string> teleportOriginAccounts = new(StringComparer.Ordinal);
    string? teleportDestinationAccount;
    Action? syncTeleportSelection;

    Control DinosPage()
    {
        try { creatureCommandCatalog ??= CreatureCommandCatalog.Load(); }
        catch (Exception ex)
        {
            return Page("Comandos de dinos", "No se pudo cargar el catálogo local.", Box(T(ex.Message, 14, muted)));
        }

        var query = Input(placeholder: "Buscar dino, variante o mapa…");
        var creatures = new ListBox { Height = 330, MinHeight = 220, Background = B(field), FontSize = 13 };
        var mode = new ComboBox { ItemsSource = new[] { "Salvaje · SpawnDino", "Domesticado · GMSummon" }, SelectedIndex = 0, MinWidth = 260 };
        var level = new Slider { Minimum = 1, Maximum = 1000, Value = 150, TickFrequency = 1, IsSnapToTickEnabled = true, MinWidth = 320 };
        var levelValue = T("Nivel: 150", 14, state.Accent, true);
        var female = new CheckBox { Content = "Quiero hembra" };
        var selected = T("Selecciona una criatura para ver el comando.", 14, muted);
        var preview = Input(placeholder: "El comando aparecerá aquí…");
        preview.IsReadOnly = true;
        var genderNote = T("ARK no ofrece un parámetro vanilla fiable para forzar el sexo. Si marcas hembra, el sexo seguirá siendo aleatorio; revisa el dino y vuelve a invocar si hace falta.", 12, "#e8b96e");
        genderNote.IsVisible = false;
        CreatureCommandEntry? chosen = null;

        void UpdatePreview()
        {
            int requestedLevel = (int)Math.Round(level.Value, MidpointRounding.AwayFromZero);
            levelValue.Text = "Nivel solicitado: " + requestedLevel.ToString(CultureInfo.InvariantCulture);
            if (chosen == null) { selected.Text = "Selecciona una criatura para ver el comando."; preview.Text = ""; return; }

            string command;
            if (mode.SelectedIndex == 1)
            {
                int baseLevel = Math.Max(1, (int)Math.Round(requestedLevel / 1.5, MidpointRounding.AwayFromZero));
                command = $"admincheat GMSummon \"{chosen.EntityId}\" {baseLevel.ToString(CultureInfo.InvariantCulture)}";
                selected.Text = $"{chosen.Name} · Domesticado · nivel base {baseLevel}, nivel final aproximado {Math.Round(baseLevel * 1.5)}";
            }
            else
            {
                command = $"admincheat SpawnDino \"{chosen.Blueprint}\" 500 0 0 {requestedLevel.ToString(CultureInfo.InvariantCulture)}";
                selected.Text = $"{chosen.Name} · Salvaje · nivel {requestedLevel} · mapa/lista: {chosen.Map}";
            }
            preview.Text = command;
            genderNote.IsVisible = female.IsChecked == true;
        }

        void FilterCreatures()
        {
            var term = query.Text?.Trim() ?? "";
            creatures.ItemsSource = creatureCommandCatalog!.Items
                .Where(item => term.Length == 0 || (item.Name + " " + item.Category + " " + item.Map + " " + item.EntityId).Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Map, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        async Task CopyCommand()
        {
            if (string.IsNullOrWhiteSpace(preview.Text)) { Notify("Busca y selecciona un dino primero."); return; }
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) { Notify("No está disponible el portapapeles en este equipo."); return; }
            await clipboard.SetTextAsync(preview.Text);
            Notify("Comando copiado. Pégalo en la consola del juego; no se envió por RCON.");
        }

        creatures.SelectionChanged += (_, _) => { chosen = creatures.SelectedItem as CreatureCommandEntry; UpdatePreview(); };
        query.TextChanged += (_, _) => FilterCreatures();
        mode.SelectionChanged += (_, _) => UpdatePreview();
        level.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdatePreview(); };
        female.IsCheckedChanged += (_, _) => UpdatePreview();
        FilterCreatures();

        var controls = Box(Stack(
            T($"Catálogo oficial: {creatureCommandCatalog.Items.Count} entradas entre especies, variantes y mapas. Algunas requieren el mapa o DLC correspondiente.", 13, muted),
            T("Invocar cerca de ti", 16, state.Accent, true),
            T("Elige el tipo de aparición, ajusta el nivel y copia el comando. La consola del juego usa la ubicación del admin que lo ejecuta.", 12, muted),
            Row(mode), levelValue, level, Row(female), genderNote,
            selected, preview, Row(Btn("Copiar comando", () => _ = CopyCommand(), true))));
        return Page("Comandos de dinos", "Busca criaturas oficiales y copia el comando para la consola del juego.",
            Box(Stack(query, creatures)), controls,
            Box(T("Fuente de IDs y rutas: ARK Official Community Wiki · Creature IDs. Catálogo guardado localmente; no se descarga nada al abrir la app.", 11, muted)));
    }

    Control TeleportPlayersPage()
    {
        var online = players.OrderBy(player => player.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var originSearch = Input(placeholder: "Buscar personas conectadas…");
        var destinationSearch = Input(placeholder: "Buscar destino…");
        var originChoices = Stack();
        var destinationChoices = Stack();
        var status = T("Selecciona una o varias personas conectadas y un destino.", 13, muted);
        var commands = Stack();
        var sourceSummary = T("Personas que se moverán: 0", 14, state.Accent, true);

        string IdentityLabel(OnlinePlayer p) => p.CharacterIdVerified && p.CharacterId is > 0
            ? $"ID {p.CharacterId} · confirmado y recordado"
            : p.CharacterId is > 0 ? $"ID {p.CharacterId} · falta confirmar"
            : "Falta PlayerDataID";

        void BuildCommands()
        {
            commands.Children.Clear();
            var selected = players.Where(p => teleportOriginAccounts.Contains(p.AccountId)).ToArray();
            var to = players.FirstOrDefault(p => p.AccountId == teleportDestinationAccount);
            sourceSummary.Text = $"Personas que se moverán: {selected.Length}";
            if (selected.Length == 0 || to == null)
            {
                status.Text = "Marca quién se moverá y elige a quién quieres usar como destino.";
                return;
            }
            if (selected.Any(p => p.AccountId == to.AccountId))
            {
                status.Text = "El destino no puede ser también una de las personas que se moverán.";
                return;
            }
            var pending = selected.Where(p => !p.CharacterIdVerified || p.CharacterId is null or 0).ToList();
            if (!to.CharacterIdVerified || to.CharacterId is null or 0) pending.Add(to);
            if (pending.Count > 0)
            {
                status.Text = $"Falta confirmar el PlayerDataID de {pending.Count} persona(s). Se recordará para este servidor y mapa.";
                return;
            }

            var stepOne = $"admincheat TeleportToPlayer {to.CharacterId!.Value.ToString(CultureInfo.InvariantCulture)}";
            commands.Children.Add(T("1 · Lleva tu admin hasta el destino", 14, state.Accent, true));
            var first = Input(stepOne); first.IsReadOnly = true; commands.Children.Add(first);
            commands.Children.Add(Row(Btn("Copiar paso 1", () => _ = CopyCommand(stepOne, "Paso 1"))));
            commands.Children.Add(T("2 · Trae cada persona seleccionada hasta tu admin", 14, state.Accent, true));
            int index = 0;
            foreach (var player in selected)
            {
                index++;
                int stepNumber = index + 1;
                var command = $"admincheat TeleportPlayerIDToMe {player.CharacterId!.Value.ToString(CultureInfo.InvariantCulture)}";
                var row = Stack(T($"{index}. {player.Name}", 13, bold: true), Input(command));
                ((TextBox)((StackPanel)row).Children[1]).IsReadOnly = true;
                commands.Children.Add(Box(row));
                commands.Children.Add(Row(Btn($"Copiar paso {stepNumber}", () => _ = CopyCommand(command, $"Paso {stepNumber}"), index == selected.Length)));
            }
            status.Text = $"Primero tu admin va con {to.Name}; después cada persona seleccionada llega hasta tu admin. El destino no se mueve. Ejecuta los comandos en orden desde el juego; no se envían por RCON.";
        }

        async Task CopyCommand(string command, string label)
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) { Notify("No está disponible el portapapeles en este equipo."); return; }
            await clipboard.SetTextAsync(command);
            Notify(label + " copiado. Pégalo en la consola dentro del juego.");
        }

        void RenderChoices()
        {
            originChoices.Children.Clear(); destinationChoices.Children.Clear();
            var currentOnline = players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            teleportOriginAccounts.IntersectWith(currentOnline.Select(p => p.AccountId));
            if (!currentOnline.Any(p => p.AccountId == teleportDestinationAccount)) teleportDestinationAccount = null;
            var sourceTerm = originSearch.Text?.Trim() ?? "";
            var destinationTerm = destinationSearch.Text?.Trim() ?? "";
            var sourceMatches = currentOnline.Where(p => (p.Name + " " + p.AccountId).Contains(sourceTerm, StringComparison.OrdinalIgnoreCase)).ToArray();
            var destinationMatches = currentOnline.Where(p => (p.Name + " " + p.AccountId).Contains(destinationTerm, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sourceMatches.Length == 0) originChoices.Children.Add(T(currentOnline.Length == 0 ? "No hay jugadores conectados. Los cuerpos de personas desconectadas no aparecen aquí." : "No hay coincidencias.", 13, muted));
            foreach (var player in sourceMatches)
            {
                var check = new CheckBox { Content = Stack(T(player.Name, 14, bold: true), T(IdentityLabel(player), 12, player.CharacterIdVerified ? state.Accent : muted)), IsChecked = teleportOriginAccounts.Contains(player.AccountId) };
                var card = new Border { Child = check, Padding = new Thickness(12, 8), Margin = new Thickness(0, 3), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = B(teleportOriginAccounts.Contains(player.AccountId) ? state.Accent : line), Background = B(teleportOriginAccounts.Contains(player.AccountId) ? panel : bg) };
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) { if (player.AccountId == teleportDestinationAccount) teleportDestinationAccount = null; teleportOriginAccounts.Add(player.AccountId); }
                    else teleportOriginAccounts.Remove(player.AccountId);
                    RenderChoices();
                };
                originChoices.Children.Add(card);
            }
            if (destinationMatches.Length == 0) destinationChoices.Children.Add(T("No hay coincidencias.", 13, muted));
            foreach (var player in destinationMatches)
            {
                var chosen = teleportDestinationAccount == player.AccountId;
                var cardButton = Btn("", () =>
                {
                    if (teleportOriginAccounts.Contains(player.AccountId)) teleportOriginAccounts.Remove(player.AccountId);
                    teleportDestinationAccount = player.AccountId;
                    RenderChoices();
                }, primary: chosen);
                cardButton.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                cardButton.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                cardButton.Content = Stack(T((chosen ? "●  " : "○  ") + player.Name, 14, bold: true), T(IdentityLabel(player), 12, player.CharacterIdVerified ? state.Accent : muted));
                cardButton.Padding = new Thickness(12, 8); cardButton.Margin = new Thickness(0, 3);
                destinationChoices.Children.Add(cardButton);
            }
            BuildCommands();
        }

        async Task ConfirmPendingIdentities()
        {
            var accounts = teleportOriginAccounts.ToList();
            if (teleportDestinationAccount != null) accounts.Add(teleportDestinationAccount);
            foreach (var account in accounts.Distinct(StringComparer.Ordinal))
            {
                var player = players.FirstOrDefault(p => p.AccountId == account);
                if (player != null && (!player.CharacterIdVerified || player.CharacterId is null or 0))
                    await VerifyPlayerIdentity(player);
            }
            RenderChoices();
        }

        async Task ExecuteTeleportInGame()
        {
            var selected = players.Where(p => teleportOriginAccounts.Contains(p.AccountId)).ToArray();
            var destination = players.FirstOrDefault(p => p.AccountId == teleportDestinationAccount);
            if (selected.Length == 0 || destination == null) { Notify("Selecciona las personas conectadas y un destino."); return; }
            if (selected.Any(p => p.AccountId == destination.AccountId)) { Notify("El destino no puede estar en la lista de personas que se moverán."); return; }
            if (selected.Any(p => !p.CharacterIdVerified || p.CharacterId is null or 0) || !destination.CharacterIdVerified || destination.CharacterId is null or 0)
            { Notify("Confirma y recuerda primero los PlayerDataID que faltan."); return; }

            var sequence = new List<string> { $"admincheat TeleportToPlayer {destination.CharacterId!.Value.ToString(CultureInfo.InvariantCulture)}" };
            sequence.AddRange(selected.Select(p => $"admincheat TeleportPlayerIDToMe {p.CharacterId!.Value.ToString(CultureInfo.InvariantCulture)}"));
            var dialog = Dialog("Confirmar teletransporte", 620, 390);
            var summary = T($"Destino: {destination.Name}\nSe moverán: {string.Join(", ", selected.Select(p => p.Name))}\n\nARK debe estar abierto, conectado al servidor «{connectedProfile?.Name}» y con la consola admin habilitada. La app abrirá la consola con Tab y enviará los pasos en orden.", 14, muted);
            dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(T("¿Ejecutar ahora en ARK?", 20, bold: true), summary,
                T("El resultado depende de que el juego acepte la tecla Tab y los comandos. La app no puede leer la respuesta interna del juego; verifica las posiciones después.", 12, "#e8b96e"),
                Row(Btn("Ejecutar en ARK", () => dialog.Close(true), true), Btn("Cancelar", () => dialog.Close(false)))) };
            if (!await dialog.ShowDialog<bool>(this)) return;
            if (!IsConnected) { Notify("Conecta RCON para confirmar que la lista de jugadores sigue vigente."); return; }

            var gameWindow = FindArkGameWindow();
            if (gameWindow == IntPtr.Zero) { Notify("No encontré ARK abierto. Inicia el juego y vuelve a intentarlo."); return; }
            try
            {
                ShowWindowAsync(gameWindow, 9);
                SetForegroundWindow(gameWindow);
                await Task.Delay(800);
                if (GetForegroundWindow() != gameWindow) { Notify("No pude activar la ventana de ARK. Déjala al frente y vuelve a intentarlo."); return; }
                SendTeleportKey(0x09); // Tab
                await Task.Delay(350);
                for (int i = 0; i < sequence.Count; i++)
                {
                    if (GetForegroundWindow() != gameWindow)
                        throw new InvalidOperationException("Se perdió el foco de ARK durante la secuencia. Detuve los pasos restantes.");
                    SendTeleportText(sequence[i]);
                    SendTeleportKey(0x0D); // Enter
                    await Task.Delay(i == 0 ? 1800 : 700);
                }
                SendTeleportKey(0x09); // close the game console
                Notify("Comandos enviados a la consola de ARK. Comprueba que cada jugador quedó en el destino elegido.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            { Notify("No se pudo enviar al juego: " + ex.Message); }
        }

        originSearch.TextChanged += (_, _) => RenderChoices();
        destinationSearch.TextChanged += (_, _) => RenderChoices();
        var verifyPending = Btn("Confirmar IDs que faltan…", () => _ = ConfirmPendingIdentities());
        var execute = Btn("Ejecutar en ARK…", () => _ = ExecuteTeleportInGame(), primary: true);
        var refresh = AsyncBtn("Actualizar jugadores conectados", RefreshPlayersClicked, true);
        var clear = Btn("Limpiar selección", () => { teleportOriginAccounts.Clear(); teleportDestinationAccount = null; RenderChoices(); });
        syncTeleportSelection = RenderChoices;
        RenderChoices();

        return Page("Teletransportar jugadores", "Selecciona varias personas conectadas y un destino. Puedes buscar por nombre o cuenta.",
            Box(Stack(T("Quiénes se mueven · puedes elegir varios", 16, state.Accent, true), originSearch,
                new ScrollViewer { Content = originChoices, MaxHeight = 270, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }, sourceSummary)),
            Box(Stack(T("Destino · elige una persona", 16, state.Accent, true), destinationSearch,
                new ScrollViewer { Content = destinationChoices, MaxHeight = 220, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
                Row(refresh, verifyPending, clear))),
            Box(Stack(T("Comandos · ejecutar en orden", 16, state.Accent, true), status, commands)),
            Box(Stack(Row(execute), T("Solo aparecen jugadores conectados, incluidos los inconscientes que sigan dentro del servidor. Si alguien cerró el juego y dejó el personaje dormido, no sale en ListPlayers. Las confirmaciones de ID se recuerdan por servidor, mapa y jugador. También puedes copiar los pasos y ejecutarlos manualmente desde la consola del juego.", 12, muted))));
    }
}
