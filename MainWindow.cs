using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace ArkManager;

public partial class MainWindow : Window
{
    readonly StateStore store;
    readonly Settings state;
    readonly Dictionary<string, Bitmap> images = new();
    readonly string[] sections = ["Consola", "Chat", "Herramientas", "Jugadores", "IDs de personaje", "Administración", "Entregar ítem", "Dinos", "Teletransportar", "Alertas", "Perfiles", "Ajustes"];
    readonly string[] icons = ["⌂", "☏", "ϟ", "♙", "♙", "⚙", "▣", "◈", "⇄", "♧", "▣", "⚙"];
    string section = "Consola";
    string notice = "RCON desconectado · Introduce tus datos en Perfiles y pulsa Conectar";
    string bg = "#071321", panel = "#091a29", field = "#152637", text = "#eef7ff", muted = "#acbdcc", line = "#294559";
    readonly List<string> localAlerts = [];
    TextBlock? notification;
    public MainWindow()
    {
        Title = "ITA Dino Manager — Beta 2.6.1 · Desconectado";
        Width = 1480; Height = 920; MinWidth = 1120; MinHeight = 780;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using (var stream = AssetLoader.Open(new Uri("avares://Beta/Assets/ita-manager.ico")))
            Icon = new WindowIcon(stream);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var overridePath = Program.Arguments.FirstOrDefault(a => a.StartsWith("--data-dir="))?.Split('=', 2)[1];
        store = new StateStore(System.IO.Path.Combine(overridePath ?? System.IO.Path.Combine(data, "ArkManagerAvalonia"), "settings.json"));
        state = store.Load();
        if (store.Warning != null) notice = store.Warning;
        foreach (var asset in new[] { "dino-header", "dino-sidebar", "theme-dark", "theme-light", "ita-logo" })
            images[asset] = new Bitmap(AssetLoader.Open(new Uri($"avares://Beta/Assets/{asset}." + (asset is "theme-dark" or "theme-light" ? "jpg" : "png"))));
        foreach (var asset in new[] { "delivery-item-gauntlets", "delivery-item-helmet", "delivery-item-leggings", "delivery-item-boots", "delivery-item-cap", "delivery-item-chest", "delivery-item-hat" })
            images[asset] = new Bitmap(AssetLoader.Open(new Uri($"avares://Beta/Assets/{asset}.jpg")));
        images["delivery-item-hat-v2"] = new Bitmap(AssetLoader.Open(new Uri("avares://Beta/Assets/delivery-item-hat-v2.png")));
        images["dino-island"] = images["dino-header"];
        images["dino-theme"] = images["dino-header"];
        InitializeRcon();
        InitializeToolsScheduler();
        Render();
        if (Program.Arguments.Contains("--ui-test")) Opened += async (_, _) => await UiTest();
        if (Program.Arguments.Contains("--ui-rcon-test")) Opened += async (_, _) => await UiRconTest();
    }
    IBrush B(string hex) => Brush.Parse(hex);
    IBrush AccentGradient() => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(Color.Parse(state.Accent), 0), new GradientStop(Color.Parse("#073349"), 1)]
    };
    TextBlock T(string value, double size = 14, string? color = null, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = B(color ?? text), FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };
    StackPanel Stack(params Control[] children)
    {
        var stack = new StackPanel { Spacing = 12 };
        foreach (var c in children) stack.Children.Add(c);
        return stack;
    }
    WrapPanel Row(params Control[] children)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in children) { c.Margin = new Thickness(0, 0, 9, 8); row.Children.Add(c); }
        return row;
    }
    Button Btn(string label, Action? action = null, bool primary = false, bool danger = false)
    {
        var button = new Button
        {
            Content = label, Padding = new Thickness(13, 9), CornerRadius = new CornerRadius(8),
            Background = primary ? AccentGradient() : B(danger ? "#842c3a" : field),
            Foreground = primary || danger ? Brushes.White : B(text),
            BorderBrush = B(primary ? state.Accent : danger ? "#b54051" : line), BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = action != null
        };
        if (action != null) button.Click += (_, _) => action();
        return button;
    }
    Image Pic(string key, double height = double.NaN) => new() { Source = images[key], Stretch = Stretch.UniformToFill, Height = height };
    Border Box(Control child, Thickness? padding = null) => new()
    {
        Child = child, Background = B(panel), BorderBrush = B(line), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(13), Padding = padding ?? new Thickness(16), ClipToBounds = true
    };
    Control Card(string title, Control body, Control? footer = null, Control? action = null)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("51,*,Auto") };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(14, 0) };
        header.Children.Add(T(title, 17, bold: true));
        if (action != null) { Grid.SetColumn(action, 1); header.Children.Add(action); }
        var head = new Border { Background = B(field), BorderBrush = B(line), BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        grid.Children.Add(head); Grid.SetRow(body, 1); grid.Children.Add(body);
        if (footer != null) { Grid.SetRow(footer, 2); grid.Children.Add(footer); }
        return Box(grid, new Thickness(0));
    }
    TextBox Input(string? value = null, string? placeholder = null) => new()
    {
        Text = value, Watermark = placeholder, Background = B(field), Foreground = B(text),
        BorderBrush = B(line), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8), MinHeight = 38
    };
    void Notify(string message) { notice = message; if (notification != null) notification.Text = message; }
    bool Persist()
    {
        try { store.Save(state); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Notify("Error de guardado local. Revisa el acceso a la carpeta de ajustes."); return false; }
    }
    void Navigate(string next) { section = next; Render(); }
    void SelectProfile(string id) { if (!MayEditProfiles()) return; state.SelectedId = id; Persist(); Render(); }
    void ApplyTheme(string theme) { state.Theme = theme; Persist(); Render(); }
    void Accent(string accent) { state.Accent = accent; Persist(); Render(); }
    void Render()
    {
        LoadChatHistoryForSelectedProfile();
        Title = "ITA Dino Manager — Beta 2.6.1 · " + (IsConnected ? "RCON listo" : connecting ? "Conectando" : "Desconectado");
        serverButtons.Clear();
        liveConsole = null; liveChatPanel = null; liveChatFilterPanel = null; liveChatScroll = null; liveChatStatus = null; livePlayers = null; liveCount = null; saveStatus = null; chatRecipientButton = null; chatMessageInput = null; chatFilterInput = null;
        liveDeliveryAvailablePicker = null; liveDeliverySelectedPicker = null; liveDeliverySummary = null; deliveryPlayersUpdated = null;
        syncTeleportSelection = null;
        var light = state.Theme == "light";
        RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        bg = light ? "#bdd8ef" : state.Theme == "minimal" ? "#10151d" : "#071321";
        panel = light ? "#eef6ff" : state.Theme == "minimal" ? "#151b27" : "#091a29";
        field = light ? "#dce9f5" : state.Theme == "minimal" ? "#222c3b" : "#152637";
        text = light ? "#132b40" : "#eef7ff"; muted = light ? "#46637b" : "#acbdcc"; line = light ? "#8daec7" : "#294559";
        Background = B(bg);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,68"), Margin = new Thickness(16, 11, 16, 0) };
        var workbench = new Grid { ColumnDefinitions = new ColumnDefinitions("*,248") };
        var shell = new Grid { RowDefinitions = new RowDefinitions("108,*") };
        var header = new Grid { ClipToBounds = true };
        // The edited panorama is centered in its image canvas. Display only the artwork strip.
        header.Children.Add(new Border { Background = new ImageBrush(images["dino-header"])
        {
            SourceRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
            Stretch = Stretch.UniformToFill
        } });
        header.Children.Add(new Border { Background = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative), GradientStops = [new GradientStop(Color.Parse("#061321"), 0), new GradientStop(Color.Parse("#ed061321"), .28), new GradientStop(Color.Parse("#00061321"), .65)] } });
        var mast = new Grid { ColumnDefinitions = new ColumnDefinitions("88,*,Auto"), Margin = new Thickness(26, 15) };
        var emblem = Pic("ita-logo", 78); mast.Children.Add(emblem);
        var heading = Stack(T("ITA Dino Manager", 32, "#eef7ff", true), T("Control RCON ASE / ASA · herramienta independiente", 14, "#b1bdcb"));
        heading.Spacing = 2; heading.Margin = new Thickness(12, 0, 0, 0); Grid.SetColumn(heading, 1); mast.Children.Add(heading);
        var beta = T("BETA 2.6.1 / RCON", 13, "#eef7ff", true); Grid.SetColumn(beta, 2); mast.Children.Add(beta);
        header.Children.Add(mast); shell.Children.Add(header);
        var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("218,*") }; Grid.SetRow(inner, 1); shell.Children.Add(inner);
        var sidebar = new Grid { Background = B(panel), ClipToBounds = true };
        var art = Pic("dino-sidebar", 245); art.VerticalAlignment = VerticalAlignment.Bottom; art.Opacity = .85; sidebar.Children.Add(art);
        var menu = new StackPanel { Spacing = 6, Margin = new Thickness(13, 12), VerticalAlignment = VerticalAlignment.Top };
        for (int i = 0; i < sections.Length; i++)
        {
            var target = sections[i]; var button = Btn($"{icons[i]}    {target}", () => Navigate(target));
            button.Height = 54; button.FontSize = 16; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Background = target == section ? AccentGradient() : Brushes.Transparent;
            button.Foreground = target == section ? Brushes.White : B(text);
            button.BorderBrush = target == section ? B(state.Accent) : Brushes.Transparent;
            menu.Children.Add(button);
        }
        sidebar.Children.Add(menu); inner.Children.Add(sidebar);
        var content = new Grid { RowDefinitions = new RowDefinitions("68,*,43,30") }; Grid.SetColumn(content, 1); inner.Children.Add(content);
        content.Children.Add(Toolbar());
        var page = BuildContent(); page.Margin = new Thickness(11); Grid.SetRow(page, 1); content.Children.Add(page);
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = B(field), Margin = new Thickness(0), };
        var profileLabel = T("▤  Perfil: " + (state.Selected?.ToString() ?? "Sin perfil"), 12); profileLabel.Margin = new Thickness(16, 0); bottom.Children.Add(profileLabel);
        var status = T((IsConnected ? "RCON autenticado" : "RCON desconectado") + "   •   Alertas: " + localAlerts.Count, 12, muted); status.Margin = new Thickness(8); Grid.SetColumn(status, 1); bottom.Children.Add(status);
        Grid.SetRow(bottom, 2); content.Children.Add(bottom);
        notification = T(notice, 11, muted); notification.Margin = new Thickness(12, 0); Grid.SetRow(notification, 3); content.Children.Add(notification);
        var shellBorder = Box(shell, new Thickness(0)); shellBorder.CornerRadius = new CornerRadius(24); shellBorder.Margin = new Thickness(0, 0, 17, 0); workbench.Children.Add(shellBorder);
        var themePanel = ThemePanel(); Grid.SetColumn(themePanel, 1); workbench.Children.Add(themePanel); root.Children.Add(workbench);
        var features = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*") };
        string[] labels = ["Características del diseño", "▣  Interfaz moderna", "▱  Perfiles de servidor", "◉  Colores editables", "ϟ  Accesos rápidos", "♧  Alertas y eventos"];
        for (int i = 0; i < labels.Length; i++) { var label = T(labels[i], 13, i == 0 ? state.Accent : muted, i == 0); Grid.SetColumn(label, i); features.Children.Add(label); }
        Grid.SetRow(features, 1); root.Children.Add(features); Content = root;
    }
    Control ThemePanel()
    {
        var themes = Stack(T("Variantes de tema", 19, bold: true));
        foreach (var (key, image, title) in new[] { ("epic", "dino-theme", "Épico (Dinosaurios)"), ("minimal", "theme-dark", "Oscuro (Minimal)"), ("light", "theme-light", "Claro") })
        {
            var button = Btn("", () => ApplyTheme(key)); button.Padding = new Thickness(0); button.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (image == "dino-theme")
            {
                var preview = new Grid(); preview.Children.Add(Pic(image, 78));
                preview.Children.Add(new Border { Background = B("#aa061321"), Child = T(title, 14, "#eef7ff", true), Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Bottom });
                button.Content = preview;
            }
            else button.Content = Pic(image, 78);
            button.BorderThickness = new Thickness(2); button.BorderBrush = B(state.Theme == key ? state.Accent : line); ToolTip.SetTip(button, title); themes.Children.Add(button);
        }
        themes.Children.Add(T("Paleta sugerida", 18, bold: true));
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var color in new[] { "#00ded8", "#8050df", "#298be8", "#2ac345", "#ff9d18", "#f0474b" })
        {
            var swatch = Btn("", () => Accent(color)); swatch.Width = 34; swatch.Height = 34; swatch.Padding = new Thickness(0); swatch.Background = B(color);
            swatch.BorderBrush = state.Accent == color ? Brushes.White : Brushes.Transparent; swatch.BorderThickness = new Thickness(2); ToolTip.SetTip(swatch, color); swatches.Children.Add(swatch);
        }
        themes.Children.Add(swatches);
        themes.Children.Add(T("Estilo de botones", 18, bold: true));
        foreach (var button in new[] { Btn("➤  Primario", () => Navigate("Consola"), true), Btn("☏  Secundario", () => Navigate("Chat")), Btn("♧  Peligro", () => Navigate("Alertas"), danger: true), Btn("ϟ  Con icono   ⌄", () => Navigate("Ajustes")) })
        { button.HorizontalAlignment = HorizontalAlignment.Stretch; themes.Children.Add(button); }
        themes.Children.Add(T("Los cambios se guardan automáticamente en este equipo.", 12, muted));
        return new ScrollViewer { Content = themes, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }
    Control BuildContent()
    {
        if (section == "Consola")
        {
            var dashboard = new Grid { ColumnDefinitions = new ColumnDefinitions("1.3*,*"), RowDefinitions = new RowDefinitions("1.12*,*") };
            var console = ConsoleCard(); console.Margin = new Thickness(0, 0, 6, 6); dashboard.Children.Add(console);
            var quickCommands = QuickCommandsCard(); quickCommands.Margin = new Thickness(0, 6, 6, 0); Grid.SetRow(quickCommands, 1); dashboard.Children.Add(quickCommands);
            var players = PlayersCard(); players.Margin = new Thickness(6, 0, 0, 6); Grid.SetColumn(players, 1); dashboard.Children.Add(players);
            var status = StatusCard(); status.Margin = new Thickness(6, 6, 0, 0); Grid.SetColumn(status, 1); Grid.SetRow(status, 1); dashboard.Children.Add(status);
            return dashboard;
        }
        if (section == "Chat") return ChatPage();
        if (section == "Herramientas") return ToolsPage();
        if (section == "Jugadores") return Page("Jugadores conectados", "Steam/EOS es el ID de cuenta; las entregas necesitan además el ID interno del personaje verificado.", PlayersCard());
        if (section == "IDs de personaje") return IdentityPage();
        if (section == "Administración") return AdminPage();
        if (section == "Entregar ítem") return DeliveryPage();
        if (section == "Dinos") return DinosPage();
        if (section == "Teletransportar") return TeleportPlayersPage();
        if (section == "Alertas") return AlertsPage();
        if (section == "Perfiles") return ProfilesPage();
        return SettingsPage();
    }
    Control Page(string title, string subtitle, params Control[] children)
    {
        var stack = Stack(T(title, 24, bold: true), T(subtitle, 14, muted));
        foreach (var c in children) stack.Children.Add(c);
        return new ScrollViewer { Content = stack };
    }
    Control AlertsPage()
    {
        var alerts = Stack(T("Eventos recientes (" + localAlerts.Count + ")", 18, bold: true));
        foreach (var alert in localAlerts.AsEnumerable().Reverse().Take(50)) alerts.Children.Add(T(alert, 14, muted));
        if (localAlerts.Count == 0) alerts.Children.Add(T("Los avisos de conexión y entradas o salidas aparecerán aquí.", 14, muted));
        alerts.Children.Add(Btn("Limpiar eventos", () => { localAlerts.Clear(); Render(); }));

        var entries = state.ActionHistory.GetValueOrDefault(state.SelectedId) ?? [];
        var actions = Stack(T($"Historial RCON · {state.Selected?.Name ?? "servidor"} ({entries.Count})", 18, bold: true));
        actions.Children.Add(T("Se guardan los comandos de acción y su respuesta. Las consultas periódicas de jugadores y chat se omiten.", 12, muted));
        actions.Children.Add(Btn("Exportar historial CSV…", () => _ = ExportActionHistory(), true));
        foreach (var entry in entries.AsEnumerable().Reverse().Take(30))
            actions.Children.Add(T($"{entry.At.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {(string.IsNullOrWhiteSpace(entry.Target) ? "Todos / sin destinatario" : entry.Target)}\n{entry.Command}\n{entry.Result}", 13, muted));
        if (entries.Count == 0) actions.Children.Add(T("Todavía no hay acciones RCON guardadas para este perfil.", 14, muted));

        return Page("Alertas y actividad", "Avisos de conexión y actividad RCON de este perfil.", Box(alerts), Box(actions));
    }
    Control ProfilesPage()
    {
        var cards = new WrapPanel();
        foreach (var p in state.Profiles)
        {
            var card = Box(Stack(T(p.Edition == "ASA" ? "ARK: Survival Ascended" : "ARK: Survival Evolved", 14), T(p.Edition, 24, state.Accent, true), T(p.Name, 14, muted),
                Btn(p.Id == state.SelectedId ? "Perfil actual" : "Abrir perfil", () => SelectProfile(p.Id)), Btn("Editar", () => EditProfile(p)), Btn("Borrar…", () => ConfirmDelete(p), danger: true)));
            card.Width = 275; card.Margin = new Thickness(0, 0, 12, 12); cards.Children.Add(card);
        }
        return Page("Perfiles de servidor", "ASE y ASA comparten la interfaz. Guardar un perfil no inicia una conexión.", cards,
            Btn("+ Nuevo perfil", () => EditProfile(null), true), Box(T("Configura host, puerto y contraseña RCON. Recordar contraseña es opcional y utiliza Windows DPAPI; nunca texto plano.", 14, muted)));
    }
    Window Dialog(string title, int width, int height) => new() { Title = title, Width = width, Height = height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B(panel), RequestedThemeVariant = RequestedThemeVariant };
    async void ConfirmDelete(ServerProfile profile)
    {
        if (!MayEditProfiles()) return;
        var dialog = Dialog("Borrar perfil", 430, 220);
        dialog.Content = new Border { Padding = new Thickness(24), Child = Stack(T("¿Borrar «" + profile.Name + "»?", 18), T("Solo se eliminará la configuración local.", 14, muted), Row(Btn("Borrar", () =>
        {
            try { secrets.Delete(profile.Id); passwords.Remove(profile.Id); }
            catch { Notify("No se pudo borrar la contraseña protegida."); return; }
            var old = state.Profiles.ToList(); var id = state.SelectedId;
            state.Profiles.Remove(profile); if (state.SelectedId == profile.Id) state.SelectedId = state.Profiles.FirstOrDefault()?.Id ?? "";
            if (!Persist()) { state.Profiles = old; state.SelectedId = id; return; }
            dialog.Close(); Render();
        }, danger: true), Btn("Cancelar", () => dialog.Close()))) };
        await dialog.ShowDialog(this);
    }
    Control SettingsPage()
    {
        var color = Input(state.Accent, "#00ded8"); color.Width = 160;
        var checkbox = new CheckBox { Content = "Mostrar hora en alertas locales", IsChecked = state.Timestamps };
        checkbox.IsCheckedChanged += (_, _) => { state.Timestamps = checkbox.IsChecked == true; Persist(); };
        return Page("Ajustes", "Personalización guardada en este equipo.",
            Box(Stack(T("Temas y colores", 18, bold: true), Row(Btn("Épico (ARK)", () => ApplyTheme("epic")), Btn("Oscuro (Minimal)", () => ApplyTheme("minimal")), Btn("Claro", () => ApplyTheme("light"))),
                T("Color de acento personalizado (hexadecimal)", 14, muted), Row(color, Btn("Aplicar color", () => { if (!Settings.ValidColor(color.Text ?? "")) Notify("Usa un color hexadecimal como #00ded8."); else Accent(color.Text!); }, true)))),
            Box(Stack(T("Preferencias locales", 18, bold: true), checkbox, T("Reconexión manual: pulsa Conectar después de un error. Nunca se reenvían comandos automáticamente.", 14, muted))),
            Box(Stack(T("Almacenamiento", 18, bold: true), T(store.Path, 12, muted), T("Los perfiles y ajustes se conservan al cerrar. Las contraseñas recordadas se guardan aparte, protegidas por DPAPI de esta cuenta de Windows.", 14, muted))));
    }
    async Task UiTest()
    {
        var report = new List<string>();
        try
        {
            foreach (var page in sections) { Navigate(page); await Task.Delay(80); if (Content == null) throw new Exception(page); report.Add("Navigation: " + page); }
            foreach (var theme in new[] { "epic", "minimal", "light" }) { ApplyTheme(theme); await Task.Delay(80); report.Add("Theme: " + theme); }
            Accent("#8050df"); SelectProfile("asa");
            if (store.Load().Selected?.Edition != "ASA" || store.Load().Accent != "#8050df") throw new Exception("persistence");
            report.Add("PASS: rendered all pages, themes, accent, ASA selection and disk persistence; disconnected throughout.");
            File.WriteAllLines(System.IO.Path.Combine(AppContext.BaseDirectory, "ui-test-result.txt"), report);
        }
        catch (Exception ex) { File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "ui-test-result.txt"), ex.ToString()); }
        finally { Close(); }
    }
}








