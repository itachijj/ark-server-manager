using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Globalization;

namespace ArkManager;

public partial class MainWindow
{
    static readonly DataFormat<string> DeliveryAccountFormat = DataFormat.CreateStringApplicationFormat("ita-delivery-account");
    string itemQuery = "";
    string deliveryCategoryFilter = "Todas";
    string deliveryCatalogView = "Lista";
    string? selectedItemPath;
    string quantityDraft = "1", qualityDraft = "0";
    readonly HashSet<string> deliveryTargetAccounts = [];
    ListBox? liveDeliveryAvailablePicker;
    ListBox? liveDeliverySelectedPicker;
    TextBlock? liveDeliverySummary;
    Action? deliveryPlayersUpdated;

    List<OnlinePlayer> SelectedDeliveryTargets() => players.Where(p => deliveryTargetAccounts.Contains(p.AccountId)).ToList();
    void SyncDeliveryPlayers()
    {
        if (liveDeliveryAvailablePicker == null || liveDeliverySelectedPicker == null) return;
        var onlineAccounts = players.Select(p => p.AccountId).ToHashSet(StringComparer.Ordinal);
        deliveryTargetAccounts.RemoveWhere(accountId => !onlineAccounts.Contains(accountId));
        liveDeliveryAvailablePicker.ItemsSource = players.Where(p => !deliveryTargetAccounts.Contains(p.AccountId)).ToArray();
        liveDeliverySelectedPicker.ItemsSource = players.Where(p => deliveryTargetAccounts.Contains(p.AccountId)).ToArray();
        if (liveDeliverySummary != null)
            liveDeliverySummary.Text = "Destinatarios: " + deliveryTargetAccounts.Count + " · cantidad aplicada a cada persona";
        deliveryPlayersUpdated?.Invoke();
    }

    async Task VerifySelectedPlayer()
    {
        var player = SelectedPlayer;
        if (!CanSend || player == null) { Notify("Selecciona primero un jugador online en Jugadores o Entregar ítem."); return; }
        await VerifyPlayerIdentity(player);
    }

    async Task VerifyPlayerIdentity(OnlinePlayer player)
    {
        if (!CanSend) { Notify("Espera a que termine la operación RCON actual."); return; }
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        var id = Input(player.CharacterId?.ToString(CultureInfo.InvariantCulture), "PlayerDataID (entero)");
        var check = new CheckBox { Content = "Confirmo este ID y recordaré la confirmación para este servidor y mapa." };
        var hint = T(player.CharacterIdVerified
            ? $"ID {player.CharacterId} confirmado y recordado para este servidor y mapa. Puedes volver a comprobarlo aquí si cambió el personaje."
            : player.CharacterId.HasValue
            ? $"ID guardado: {player.CharacterId} · origen: {(player.IdentitySource == "archive" ? "perfil importado" : "edición manual")}. Comprueba que corresponde al personaje actual."
            : "No hay ID guardado para esta cuenta. Puedes escribirlo manualmente después de comprobar el implante.", 13, muted);
        var dialog = Dialog("Confirmar ID del personaje", 680, 450);
        var verify = Btn("Confirmar y recordar ID", () =>
        {
            if (check.IsChecked != true || !uint.TryParse(id.Text, NumberStyles.None, CultureInfo.InvariantCulture, out uint number) || number == 0)
            { hint.Text = "Escribe un PlayerDataID válido y confirma que corresponde al personaje actual."; return; }
            dialog.Close(true);
        }, true);
        dialog.Content = new Border { Padding = new Thickness(24), Child = new ScrollViewer { Content = Stack(T("Jugador: " + player.Name, 21, bold: true), T("Cuenta: " + player.AccountId, 14, state.Accent), T("Servidor: " + connectedProfile?.Name, 14), hint, T("ID interno del personaje"), id, check, Row(verify, Btn("Cancelar", () => dialog.Close(false)))) } };
        try
        {
            if (await dialog.ShowDialog<bool>(this) && IsConnected && generation == sessionGeneration)
            {
                var current = players.FirstOrDefault(p => p.AccountId == player.AccountId && p.Name == player.Name);
                if (current != null)
                {
                    var number = uint.Parse(id.Text!, NumberStyles.None, CultureInfo.InvariantCulture);
                    var identityScope = IdentityScopeKey(connectedProfile!.Id, connectedProfile.WorldName);
                    state.CharacterIdentities.TryGetValue(identityScope, out var savedRecords);
                    CharacterIdentityRecord? savedRecord = null;
                    if (savedRecords != null) savedRecords.TryGetValue(player.AccountId, out savedRecord);
                    var archiveId = savedRecord?.ArchivePlayerDataId ?? (savedRecord?.Source == "archive" ? savedRecord.PlayerDataId : null);
                    var archiveName = !string.IsNullOrWhiteSpace(savedRecord?.ArchiveCharacterName) ? savedRecord!.ArchiveCharacterName
                        : savedRecord?.Source == "archive" ? savedRecord.CharacterName : "";
                    if (!SaveIdentityRecord(identityScope, new CharacterIdentityRecord
                    {
                        AccountId = player.AccountId, CharacterName = player.Name, PlayerDataId = number,
                        ArchivePlayerDataId = archiveId, ArchiveCharacterName = archiveName,
                        ManualPlayerDataId = number, ManualCharacterName = player.Name,
                        Source = "manual", IdentityConfirmed = true, IdentityConfirmedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        ArchiveName = savedRecord?.ArchiveName ?? "", ImportedAt = savedRecord?.ImportedAt, ProfileModifiedAt = savedRecord?.ProfileModifiedAt
                    })) { Notify("No se guardó el ID; revisa el acceso al archivo de ajustes."); return; }
                    current.CharacterId = number;
                    current.CharacterName = player.Name;
                    current.IdentitySource = "manual";
                    current.CharacterIdVerified = true;
                    Notify("ID confirmado y recordado para este servidor y mapa.");
                }
            }
        }
        finally { if (generation == sessionGeneration) { networkBusy = false; Render(); } }
    }

    async Task SendDeliveryBatch(IReadOnlyList<(OnlinePlayer Target, string Command)> deliveries, string details)
    {
        if (!CanSend) { Notify("Conecta RCON o espera a que termine la operación anterior."); return; }
        if (deliveries.Count == 0) { Notify("Selecciona al menos un jugador online."); return; }
        foreach (var delivery in deliveries) Commands.ValidateSingle(delivery.Command);
        int generation = sessionGeneration;
        networkBusy = true; UpdateButtons();
        try
        {
            var preview = string.Join(Environment.NewLine, deliveries.Select(x => x.Command));
            if (!await ConfirmCommand(preview, details)) return;
            if (generation != sessionGeneration || !IsConnected) { Notify("La sesión cambió; entrega cancelada."); return; }

            // Refresh once after confirmation and before any item command goes out.
            await RefreshPlayersCore();
            foreach (var (target, _) in deliveries)
            {
                var current = players.FirstOrDefault(p => p.AccountId == target.AccountId && p.Name == target.Name);
                if (current == null || !current.CharacterIdVerified || current.CharacterId != target.CharacterId)
                { Notify($"Entrega cancelada: {target.Name} salió o su ID verificado cambió. No se enviaron objetos."); return; }
            }

            int sent = 0;
            foreach (var (target, command) in deliveries)
            {
                if (generation != sessionGeneration || !IsConnected) return;
                Log("> " + command);
                var reply = await Query(command, target.Name);
                if (generation != sessionGeneration) return;
                Log("Respuesta RCON: " + (string.IsNullOrWhiteSpace(reply.Text) ? "[vacía; resultado del ítem no confirmado]" : reply.Text));
                sent++;
            }
            Notify($"Comandos de entrega enviados: {sent}/{deliveries.Count}. Revisa el inventario de cada jugador.");
        }
        catch (FormatException ex) { if (generation == sessionGeneration) { players.Clear(); selectedAccount = null; playersUpdated = null; Alert(ex.Message); } }
        catch (Exception ex) { if (generation == sessionGeneration) ConnectionFailed(ex); }
        finally { if (generation == sessionGeneration) { networkBusy = false; UpdateLive(); } }
    }

    Control DeliveryPage()
    {
        string edition = connectedProfile?.Edition ?? state.Selected?.Edition ?? "ASE";
        var search = Input(itemQuery, "Nombre, código, huevos / egg, Blueprint path…");
        search.MinHeight = 42;
        var results = new ListBox { Height = 220, Background = B("#061a28"), FontSize = 13, SelectionMode = SelectionMode.Single };
        var iconResults = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(3) };
        var iconScroll = new ScrollViewer { Content = iconResults, Height = 220, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, IsVisible = deliveryCatalogView == "Íconos" };
        results.IsVisible = deliveryCatalogView != "Íconos";
        var itemViews = new Grid(); itemViews.Children.Add(results); itemViews.Children.Add(iconScroll);
        var count = T("", 12, muted);
        var availablePicker = new ListBox { Height = 138, Background = B("#061a28"), FontSize = 13, SelectionMode = SelectionMode.Multiple, IsEnabled = IsConnected };
        var selectedPicker = new ListBox { Height = 138, Background = B("#061a28"), FontSize = 13, SelectionMode = SelectionMode.Multiple, IsEnabled = IsConnected };
        var account = T("Destinatarios: 0 · la cantidad se aplica a cada persona", 12, muted);
        liveDeliveryAvailablePicker = availablePicker; liveDeliverySelectedPicker = selectedPicker; liveDeliverySummary = account;
        var qty = Input(quantityDraft); qty.Width = 120;
        var quality = Input(qualityDraft); quality.Width = 120;
        var qualitySwatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = B("#a9b0b8"), BorderBrush = B("#d4dde5"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
        var qualityTierLabel = T("Elige un color como objetivo aproximado.", 12, muted);
        var asBlueprint = new CheckBox { Content = "Entregar plano" };
        var numeric = new CheckBox { Content = "Usar ID numérico documentado (solo ASE)" };
        var preview = T("Selecciona un ítem y uno o más destinatarios para preparar la entrega.", 13, muted);
        var reviewItemTitle = T("Selecciona un ítem", 16, text, true);
        var detailContents = new StackPanel { Spacing = 9 };
        var detailPanel = new Border { Child = detailContents, Background = B("#061a28"), BorderBrush = B("#1d5369"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), MinHeight = 220 };
        var qualityLegend = new WrapPanel { Orientation = Orientation.Horizontal };
        var qualityLegendPanel = new Border
        {
            Child = Stack(T("Elegir rareza aproximada", 13, text, true),
                T("Al pulsar un color se carga el AQ sugerido. El IR final depende de las estadísticas del objeto y ARK decide la rareza; puede variar.", 10, muted), qualityLegend,
                T("Umbral IR de referencia: Primitivo 1 · Ramshackle 1.25 · Apprentice 2.5 · Journeyman 4.5 · Mastercraft 7 · Ascendant 10. Estos umbrales no son el AQ enviado.", 9, muted)),
            Background = B("#0a2435"), BorderBrush = B("#1d5369"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(10), IsVisible = false
        };
        var categoryButtons = new List<(string Category, Button Button)>();
        var categoryFilters = new WrapPanel { Orientation = Orientation.Horizontal };
        var categories = new[] { "Todas" }.Concat(catalog.Items.Where(i => i.Editions.Contains(edition))
            .Select(i => i.Category).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (!categories.Contains(deliveryCategoryFilter, StringComparer.OrdinalIgnoreCase)) deliveryCategoryFilter = "Todas";
        CatalogItem? chosen = null;
        List<OnlinePlayer> SelectedTargets() => SelectedDeliveryTargets();
        IEnumerable<OnlinePlayer> PickerSelection(ListBox list) => list.SelectedItems?.OfType<OnlinePlayer>() ?? Enumerable.Empty<OnlinePlayer>();
        var qualityTiers = new (string Name, string Color, string Aq)[]
        {
            ("Primitivo", "#a9b0b8", "0"),
            ("Ramshackle", "#45c65a", "1"),
            ("Apprentice", "#3987f5", "2.3"),
            ("Journeyman", "#a35bea", "3.1"),
            ("Mastercraft", "#f2c243", "5"),
            ("Ascendant", "#56d7e8", "10")
        };
        var qualityPresetButtons = new List<(Button Button, string Aq, string Color, string Name, TextBlock NameLabel)>();

        void UpdateQualityColor()
        {
            qualityLegendPanel.IsVisible = chosen?.SupportsQuality == true;
            if (chosen?.SupportsQuality != true)
            {
                qualityTierLabel.Text = "Este objeto no usa calidad";
                qualityTierLabel.Foreground = B(muted);
                qualitySwatch.IsVisible = false;
                return;
            }
            if (!decimal.TryParse(quality.Text?.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value < 0 || value > 100)
            {
                qualityTierLabel.Text = "Escribe calidad de 0 a 100";
                qualityTierLabel.Foreground = B(muted);
                qualitySwatch.IsVisible = false;
                return;
            }

            var selectedTier = qualityTiers.FirstOrDefault(tier =>
                decimal.TryParse(tier.Aq, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var aq) && aq == value);
            bool hasPreset = !string.IsNullOrEmpty(selectedTier.Name);
            qualityTierLabel.Text = hasPreset
                ? $"Objetivo aproximado: {selectedTier.Name} · AQ {selectedTier.Aq}; ARK puede variar el color"
                : $"AQ enviado: {value:0.##} · ARK calcula la rareza";
            qualityTierLabel.Foreground = B(hasPreset ? selectedTier.Color : muted);
            qualitySwatch.Background = B(hasPreset ? selectedTier.Color : "#758594");
            qualitySwatch.BorderBrush = B(hasPreset ? selectedTier.Color : "#a8b4c0");
            qualitySwatch.IsVisible = true;
            foreach (var (button, aqValue, color, name, nameLabel) in qualityPresetButtons)
            {
                bool active = decimal.TryParse(aqValue, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var aq) && aq == value;
                nameLabel.Text = (active ? "✓  " : "") + name;
                nameLabel.Foreground = B(active ? color : text);
                button.Background = B(active ? "#153f4f" : "#0a2435");
                button.BorderBrush = B(active ? color : "#244b65");
                button.BorderThickness = new Thickness(active ? 2 : 1);
            }
        }

        foreach (var tier in qualityTiers)
        {
            var swatch = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = B(tier.Color), BorderBrush = B(tier.Color), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
            var nameLabel = T(tier.Name, 10, text, true);
            var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
            name.Children.Add(swatch); name.Children.Add(nameLabel);
            var content = Stack(name, T("AQ aprox. " + tier.Aq, 9, muted)); content.Spacing = 3;
            var presetButton = Btn("", () => { quality.Text = tier.Aq; UpdateQualityColor(); Preview(); });
            presetButton.Content = content; presetButton.Width = 124; presetButton.Height = 46; presetButton.Padding = new Thickness(8, 5); presetButton.Margin = new Thickness(0, 0, 6, 6);
            ToolTip.SetTip(presetButton, $"Usar AQ aproximado {tier.Aq} para {tier.Name}. No garantiza el color final.");
            qualityPresetButtons.Add((presetButton, tier.Aq, tier.Color, tier.Name, nameLabel));
            qualityLegend.Children.Add(presetButton);
        }

        string CategoryName(string category) => category switch
        {
            "Todas" => "Todos",
            "Armor" => "Armaduras",
            "Weapons" => "Armas",
            "Ammunition" => "Munición",
            "Consumables" => "Consumibles",
            "Resources" => "Recursos",
            "Structures" => "Estructuras",
            "Tools" => "Herramientas",
            "Artifacts" => "Artefactos",
            "Eggs" => "Huevos",
            "Saddles" => "Monturas",
            "Skins" => "Aspectos",
            "Attachments" => "Accesorios",
            "Chibis" => "Chibis",
            "Trophies" => "Trofeos",
            "Seeds" => "Semillas",
            "Recipes" => "Recetas",
            "Vehicles" => "Vehículos",
            "Admin" => "Solo admin",
            _ => category
        };

        string CategoryIcon(string category) => category switch
        {
            "Armor" => "♢", "Weapons" => "⚔", "Ammunition" => "➶", "Consumables" => "✦",
            "Resources" => "◇", "Structures" => "▦", "Artifacts" => "◈", "Eggs" => "🥚",
            "Saddles" => "♞", "Skins" => "✧", "Attachments" => "⌕", "Tools" => "⚒",
            "Chibis" => "◉", "Trophies" => "♜", "Seeds" => "✿", "Recipes" => "▤", "Vehicles" => "➤", "Admin" => "⚠", _ => "▣"
        };

        string? ItemAssetKey(CatalogItem item)
        {
            var code = item.Code;
            if (code.Contains("MetalHelmet", StringComparison.OrdinalIgnoreCase)) return "helmet";
            if (code.Contains("MetalPants", StringComparison.OrdinalIgnoreCase)) return "leggings";
            if (code.Contains("FurBoots", StringComparison.OrdinalIgnoreCase)) return "boots";
            if (code.Contains("FurHelmet", StringComparison.OrdinalIgnoreCase)) return "cap";
            if (code.Contains("FurShirt", StringComparison.OrdinalIgnoreCase)) return "chest";
            if (code.Contains("ClothHelmet", StringComparison.OrdinalIgnoreCase)) return "hat-v2";
            if (code.Contains("Gauntlet", StringComparison.OrdinalIgnoreCase) || code.Contains("MetalGloves", StringComparison.OrdinalIgnoreCase)) return "gauntlets";
            return null;
        }

        Control ItemVisual(CatalogItem item, double size, bool selected = false)
        {
            var iconCacheKey = "catalog-icon:" + item.Code;
            if (!images.TryGetValue(iconCacheKey, out var catalogBitmap))
            {
                var iconUris = item.Category.Equals("Skins", StringComparison.OrdinalIgnoreCase)
                    ? new[] { $"avares://Beta/Assets/cosmetic-icons/{item.Code}.png", $"avares://Beta/Assets/item-icons/{item.Code}.png" }
                    : new[] { $"avares://Beta/Assets/item-icons/{item.Code}.png" };
                foreach (var iconUri in iconUris)
                {
                    try
                    {
                        using var stream = AssetLoader.Open(new Uri(iconUri));
                        catalogBitmap = new Bitmap(stream);
                        images[iconCacheKey] = catalogBitmap;
                        break;
                    }
                    catch { }
                }
                if (catalogBitmap == null)
                {
                    var categoryIcon = item.Category switch
                    {
                        "Ammunition" => "category-ammunition",
                        "Armor" => "category-armor",
                        "Artifacts" => "category-artifacts",
                        "Consumables" => "category-consumables",
                        "Eggs" => "category-eggs",
                        "Resources" => "category-resources",
                        "Saddles" => "category-saddles",
                        "Structures" => "category-structures",
                        "Chibis" => "category-chibis",
                        "Trophies" => "category-trophies",
                        "Seeds" => "category-seeds",
                        "Recipes" => "category-recipes",
                        "Vehicles" => "category-vehicles",
                        "Admin" => "category-admin",
                        _ => null
                    };
                    if (categoryIcon != null)
                    {
                        try
                        {
                            using var stream = AssetLoader.Open(new Uri($"avares://Beta/Assets/item-icons/{categoryIcon}.png"));
                            catalogBitmap = new Bitmap(stream);
                            images[iconCacheKey] = catalogBitmap;
                        }
                        catch { }
                    }
                }
            }
            var key = ItemAssetKey(item);
            Control visual = catalogBitmap != null
                ? new Image { Source = catalogBitmap, Width = size, Height = size, Stretch = Avalonia.Media.Stretch.Uniform }
                : key != null && images.TryGetValue("delivery-item-" + key, out var bitmap)
                    ? new Image { Source = bitmap, Width = size, Height = size, Stretch = Avalonia.Media.Stretch.UniformToFill }
                    : T(CategoryIcon(item.Category), size * .52, "#64d9e2", true);
            return new Border { Child = visual, Width = size, Height = size, CornerRadius = new CornerRadius(9), Background = B("#0b3447"), BorderBrush = B(selected ? "#35e6ea" : "#245064"), BorderThickness = new Thickness(selected ? 2 : 1), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }

        string Build()
        {
            var targets = SelectedTargets();
            if (targets.Count == 0) throw new ArgumentException("Selecciona al menos un jugador online.");
            if (chosen == null) throw new ArgumentException("Selecciona un ítem del catálogo.");
            if (!int.TryParse(qty.Text, out var amount)) throw new ArgumentException("Cantidad: usa un número entero.");
            if (!decimal.TryParse(quality.Text?.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q)) throw new ArgumentException("Calidad: usa un número entre 0 y 100.");
            if (q < 0 || q > 100) throw new ArgumentException("La calidad debe estar entre 0 y 100.");
            foreach (var target in targets) _ = Commands.Give(target, chosen, edition, amount, chosen.SupportsQuality ? q : 0, asBlueprint.IsChecked == true, numeric.IsChecked == true);
            return $"{targets.Count} jugador(es) · {chosen.Name} · cantidad {amount} por jugador";
        }
        void Preview()
        {
            quantityDraft = qty.Text ?? "1"; qualityDraft = quality.Text ?? "0";
            reviewItemTitle.Text = chosen == null
                ? "Selecciona un ítem"
                : $"Ítem seleccionado: {chosen.Name} · {CategoryName(chosen.Category)}";
            try { preview.Text = Build() + (chosen?.SupportsQuality == true ? $" · Calidad enviada {quality.Text} (ARK define rareza)" : "") + (asBlueprint.IsChecked == true ? " · Plano" : " · Objeto"); }
            catch (ArgumentException ex) { preview.Text = ex.Message; }
        }

        async void CopyItemText(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) { Notify("No está disponible el portapapeles en este equipo."); return; }
            await clipboard.SetTextAsync(value);
            Notify("Dato del catálogo copiado.");
        }

        void RenderIconResults(IEnumerable<CatalogItem> matches)
        {
            iconResults.Children.Clear();
            if (deliveryCatalogView != "Íconos") return;
            foreach (var item in matches)
            {
                bool selected = chosen?.Blueprint == item.Blueprint;
                var title = T(item.Name, 11, text, true); title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextAlignment = TextAlignment.Center;
                var tileBody = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
                tileBody.Children.Add(ItemVisual(item, 58, selected)); tileBody.Children.Add(title); tileBody.Children.Add(T(CategoryName(item.Category), 9, muted));
                var tile = Btn("", () => { results.SelectedItem = item; });
                tile.Content = tileBody; tile.Width = 112; tile.Height = 126; tile.Padding = new Thickness(7); tile.Margin = new Thickness(3);
                tile.Background = B(selected ? "#07576b" : "#0a2435"); tile.BorderBrush = B(selected ? "#35e6ea" : "#1d465a");
                ToolTip.SetTip(tile, item.Name + " · " + CategoryName(item.Category));
                iconResults.Children.Add(tile);
            }
        }

        void RenderDetails()
        {
            detailContents.Children.Clear();
            if (chosen == null)
            {
                detailContents.Children.Add(T("Elige un objeto del catálogo", 17, text, true));
                detailContents.Children.Add(T("Al seleccionarlo verás aquí su código, blueprint y notas del catálogo local.", 13, muted));
                return;
            }

            var icon = ItemVisual(chosen, 94, true);
            var heroGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("108,*"), Margin = new Thickness(0, 0, 0, 8) };
            heroGrid.Children.Add(icon);
            var itemTitle = Stack(T(chosen.Name + "  ·  " + CategoryName(chosen.Category), 19, text, true),
                new Border { Child = T("♢  " + CategoryName(chosen.Category), 11, "#66edf0", true), Background = B("#0a3445"), BorderBrush = B("#1b7182"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15), Padding = new Thickness(10, 5), HorizontalAlignment = HorizontalAlignment.Left });
            itemTitle.Spacing = 8; Grid.SetColumn(itemTitle, 1); heroGrid.Children.Add(itemTitle);
            detailContents.Children.Add(heroGrid);
            if (chosen.SupportsQuality)
                detailContents.Children.Add(qualityLegendPanel);

            Border DetailField(string heading, string value, string iconText, bool canCopy = false)
            {
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("84,*,32"), VerticalAlignment = VerticalAlignment.Center };
                line.Children.Add(T(iconText + "  " + heading, 11, "#61dce6", true));
                var valueText = T(string.IsNullOrWhiteSpace(value) ? "No disponible en el catálogo" : value, 11, text);
                valueText.FontFamily = new FontFamily("Consolas"); valueText.Margin = new Thickness(8, 0);
                Grid.SetColumn(valueText, 1); line.Children.Add(valueText);
                if (canCopy)
                {
                    var copy = Btn("⧉", () => CopyItemText(value)); copy.Width = 30; copy.Height = 30; copy.Padding = new Thickness(0); copy.FontSize = 15;
                    ToolTip.SetTip(copy, "Copiar " + heading.ToLowerInvariant()); Grid.SetColumn(copy, 2); line.Children.Add(copy);
                }
                return new Border { Child = line, Background = B("#0a2435"), BorderBrush = B("#1d465a"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8), Margin = new Thickness(0, 0, 0, 5) };
            }
            detailContents.Children.Add(DetailField("Código", chosen.Code, "⌘", true));
            detailContents.Children.Add(DetailField("Blueprint", chosen.Blueprint, "◈", true));
            if (!string.IsNullOrWhiteSpace(chosen.Notes))
                detailContents.Children.Add(DetailField("Nota", chosen.Notes, "ⓘ"));
            detailContents.Children.Add(T("Fuente del catálogo: " + chosen.Source, 10, muted));
        }

        void Choose(CatalogItem? item)
        {
            bool changedItem = !string.Equals(chosen?.Blueprint, item?.Blueprint, StringComparison.OrdinalIgnoreCase);
            chosen = item; selectedItemPath = item?.Blueprint;
            quality.IsEnabled = item?.SupportsQuality == true;
            if (changedItem)
            {
                quality.Text = "0";
                asBlueprint.IsChecked = false;
                numeric.IsChecked = false;
            }
            if (!quality.IsEnabled) quality.Text = "0";
            asBlueprint.IsEnabled = item?.SupportsBlueprint == true;
            if (!asBlueprint.IsEnabled) asBlueprint.IsChecked = false;
            numeric.IsEnabled = edition == "ASE" && item?.NumericId != null;
            if (!numeric.IsEnabled) numeric.IsChecked = false;
            UpdateQualityColor();
            RenderDetails();
            RenderIconResults(catalog.Search(edition, itemQuery).Where(i => deliveryCategoryFilter == "Todas" || string.Equals(i.Category, deliveryCategoryFilter, StringComparison.OrdinalIgnoreCase)));
            Preview();
        }

        void UpdateCategoryStyles()
        {
            foreach (var (category, button) in categoryButtons)
            {
                bool active = string.Equals(category, deliveryCategoryFilter, StringComparison.OrdinalIgnoreCase);
                button.Background = B(active ? "#07576b" : "#0b2639");
                button.BorderBrush = B(active ? "#35e6ea" : "#244b65");
                button.Foreground = B(text);
            }
        }

        Button? listViewButton = null, iconViewButton = null;
        void UpdateViewStyles()
        {
            bool list = deliveryCatalogView != "Íconos";
            results.IsVisible = list; iconScroll.IsVisible = !list;
            if (listViewButton != null)
            {
                listViewButton.Background = B(list ? "#35e6ea" : "#0b2639"); listViewButton.Foreground = B(list ? "#06111c" : text);
                listViewButton.BorderBrush = B(list ? "#35e6ea" : "#244b65");
            }
            if (iconViewButton != null)
            {
                iconViewButton.Background = B(list ? "#0b2639" : "#35e6ea"); iconViewButton.Foreground = B(list ? text : "#06111c");
                iconViewButton.BorderBrush = B(list ? "#244b65" : "#35e6ea");
            }
        }

        void Filter()
        {
            itemQuery = search.Text ?? "";
            var matches = catalog.Search(edition, itemQuery)
                .Where(i => deliveryCategoryFilter == "Todas" || string.Equals(i.Category, deliveryCategoryFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
            results.ItemsSource = matches;
            count.Text = $"{matches.Length} resultados · {edition} · catálogo {catalog.Version}";
            UpdateCategoryStyles();
            RenderIconResults(matches);
            UpdateViewStyles();
            results.SelectedItem = matches.FirstOrDefault(i => i.Blueprint == selectedItemPath);
            if (results.SelectedItem == null) Choose(null);
        }

        foreach (var category in categories)
        {
            var categoryButton = Btn(CategoryName(category), () => { deliveryCategoryFilter = category; Filter(); });
            categoryButton.Padding = new Thickness(10, 5);
            categoryButtons.Add((category, categoryButton)); categoryFilters.Children.Add(categoryButton);
        }

        listViewButton = Btn("☷  Lista", () => { deliveryCatalogView = "Lista"; Filter(); });
        iconViewButton = Btn("▦  Íconos", () => { deliveryCatalogView = "Íconos"; Filter(); });
        listViewButton.Padding = new Thickness(10, 6); iconViewButton.Padding = new Thickness(10, 6);

        results.ItemTemplate = new FuncDataTemplate<CatalogItem>((item, _) =>
        {
            if (item == null) return new Border();
            bool selected = results.SelectedItem is CatalogItem chosenItem && chosenItem.Blueprint == item.Blueprint;
            var mark = ItemVisual(item, 40, selected);
            var labels = Stack(T(item.Name, 13, text, true), T(CategoryName(item.Category), 10, muted)); labels.Spacing = 2;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("50,*"), Margin = new Thickness(8, 5) };
            row.Children.Add(mark); Grid.SetColumn(labels, 1); row.Children.Add(labels);
            return new Border { Child = row, Background = B(selected ? "#0b3447" : "#0a2435"), BorderBrush = B(selected ? "#35e6ea" : "#123648"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(3, 2) };
        });

        results.SelectionChanged += (_, _) => Choose(results.SelectedItem as CatalogItem);
        search.TextChanged += (_, _) => Filter();
        void RestoreTargets()
        {
            SyncDeliveryPlayers();
        }
        void MoveTargets(IEnumerable<OnlinePlayer> moving, bool add)
        {
            var existing = players.Select(p => p.AccountId).ToHashSet(StringComparer.Ordinal);
            foreach (var player in moving)
                if (existing.Contains(player.AccountId))
                {
                    if (add) deliveryTargetAccounts.Add(player.AccountId);
                    else deliveryTargetAccounts.Remove(player.AccountId);
                }
            selectedAccount = SelectedTargets().LastOrDefault()?.AccountId ?? selectedAccount;
            RestoreTargets();
        }
        void InstallDropTarget(ListBox list, bool add)
        {
            DragDrop.SetAllowDrop(list, true);
            DragDrop.AddDragOverHandler(list, (_, e) =>
            {
                e.DragEffects = e.DataTransfer.Contains(DeliveryAccountFormat) ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            });
            DragDrop.AddDropHandler(list, (_, e) =>
            {
                if (e.DataTransfer.TryGetValue(DeliveryAccountFormat) is string accountId)
                {
                    var player = players.FirstOrDefault(p => p.AccountId == accountId);
                    if (player != null) MoveTargets([player], add);
                }
                e.Handled = true;
            });
        }
        var playerTemplate = new FuncDataTemplate<OnlinePlayer>((player, _) =>
        {
            if (player == null) return new Border();
            var name = T(player.Name, 14, text, true);
            var identityLabel = player.CharacterIdVerified ? $"PlayerDataID {player.CharacterId} · confirmado y recordado"
                : player.CharacterId.HasValue ? $"PlayerDataID {player.CharacterId} · guardado ({(player.IdentitySource == "archive" ? "RAR" : "manual")}), pendiente de confirmar"
                : "PlayerDataID pendiente";
            var identity = T(identityLabel, 11, muted);
            var drag = T("⠿", 20, muted, true);
            drag.Cursor = new Cursor(StandardCursorType.SizeAll);
            drag.PointerPressed += async (_, e) =>
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(DeliveryAccountFormat, player.AccountId));
                await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move);
                e.Handled = true;
            };
            var labels = Stack(name, identity); labels.Spacing = 3;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 6) };
            row.Children.Add(labels); Grid.SetColumn(drag, 1); row.Children.Add(drag);
            return new Border { Child = row, Background = B(field), BorderBrush = B(line), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(3, 2) };
        });
        availablePicker.ItemTemplate = playerTemplate;
        selectedPicker.ItemTemplate = playerTemplate;
        availablePicker.SelectionChanged += (_, _) => Preview();
        selectedPicker.SelectionChanged += (_, _) => Preview();
        InstallDropTarget(availablePicker, false);
        InstallDropTarget(selectedPicker, true);
        var addTargets = Btn("Añadir →", () => MoveTargets(PickerSelection(availablePicker).ToArray(), true), true);
        var removeTargets = Btn("← Quitar", () => MoveTargets(PickerSelection(selectedPicker).ToArray(), false));
        var clearTargets = Btn("Limpiar selección", () => { deliveryTargetAccounts.Clear(); RestoreTargets(); });
        qty.TextChanged += (_, _) => Preview(); quality.TextChanged += (_, _) => { UpdateQualityColor(); Preview(); };
        asBlueprint.IsCheckedChanged += (_, _) => Preview(); numeric.IsCheckedChanged += (_, _) => Preview();
        deliveryPlayersUpdated = Preview;
        Filter();
        UpdateQualityColor();
        RestoreTargets();
        var verifyTargets = AsyncBtn("Verificar ID de seleccionados", async () =>
        {
            var targets = SelectedTargets();
            if (targets.Count == 0) { Notify("Selecciona uno o varios jugadores primero."); return; }
            foreach (var target in targets.Where(p => !p.CharacterIdVerified).ToArray())
                await VerifyPlayerIdentity(target);
            RestoreTargets();
        }, true);
        Button? refreshTargets = null;
        refreshTargets = AsyncBtn("Actualizar lista", async () =>
        {
            if (playersRefreshInFlight) return;
            refreshTargets!.Content = "Actualizando…";
            refreshTargets.IsEnabled = false;
            try { await RefreshPlayersClicked(); RestoreTargets(); }
            finally
            {
                refreshTargets.Content = "Actualizar lista";
                refreshTargets.IsEnabled = CanSend;
            }
        }, true);
        var availableCard = new Border { Child = Stack(T("Jugadores en línea", 13, text, true), availablePicker), Background = B("#081e2d"), BorderBrush = B("#1d5369"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(9) };
        var selectedCard = new Border { Child = Stack(T("Recibirán el ítem", 13, text, true), selectedPicker), Background = B("#081e2d"), BorderBrush = B("#1d5369"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(9) };
        var recipientLayout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"),
            ColumnSpacing = 12,
            RowSpacing = 10
        };
        Grid.SetColumn(account, 0); Grid.SetColumnSpan(account, 2); account.Margin = new Thickness(4, 0, 4, 0); recipientLayout.Children.Add(account);
        Grid.SetRow(availableCard, 1); recipientLayout.Children.Add(availableCard);
        Grid.SetRow(selectedCard, 1); Grid.SetColumn(selectedCard, 1); recipientLayout.Children.Add(selectedCard);
        var recipientActions = new WrapPanel { Orientation = Orientation.Horizontal };
        addTargets.Content = "Añadir seleccionados →"; addTargets.Padding = new Thickness(12, 8);
        removeTargets.Content = "← Quitar seleccionados"; removeTargets.Padding = new Thickness(12, 8);
        foreach (var action in new[] { addTargets, removeTargets, refreshTargets, verifyTargets, clearTargets })
        {
            action.Margin = new Thickness(0, 0, 8, 6);
            recipientActions.Children.Add(action);
        }
        Grid.SetRow(recipientActions, 2); Grid.SetColumnSpan(recipientActions, 2); recipientLayout.Children.Add(recipientActions);

        var quantityFields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        var amountField = Stack(T("Cantidad por jugador", 11, muted), qty); amountField.Spacing = 5;
        var qualityField = Stack(T("Calidad AQ enviada · 0 a 100", 11, muted), quality,
            T("Los objetivos de color son aproximados; ARK puede variar el resultado.", 10, muted)); qualityField.Spacing = 5;
        quantityFields.Children.Add(amountField); Grid.SetColumn(qualityField, 1); quantityFields.Children.Add(qualityField);
        var quantityOptions = new WrapPanel { Orientation = Orientation.Horizontal };
        asBlueprint.Margin = new Thickness(0, 0, 18, 6); numeric.Margin = new Thickness(0, 0, 8, 6);
        quantityOptions.Children.Add(asBlueprint); quantityOptions.Children.Add(numeric);
        var qualityColorPreview = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        qualityColorPreview.Children.Add(qualitySwatch); qualityColorPreview.Children.Add(qualityTierLabel);
        var quantityCard = new Border
        {
            Child = Stack(T("Cantidad y opciones", 14, text, true),
                T("La cantidad indicada se entrega a cada destinatario.", 11, muted),
                quantityFields, qualityColorPreview, quantityOptions,
            T("La calidad enviada no fija la rareza; ARK la calcula al generar el objeto. Calidad y plano solo se activan si el ítem los admite.", 11, muted)),
            Background = B("#081e2d"), BorderBrush = B("#1d5369"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12)
        };
        Grid.SetRow(quantityCard, 3); Grid.SetColumnSpan(quantityCard, 2); recipientLayout.Children.Add(quantityCard);

        var recipientCard = Box(Stack(T("02  ·  Elige quién recibe", 17, bold: true),
            T("Selecciona una o varias personas, añádelas a la lista de destinatarios y define la cantidad por jugador.", 12, muted), recipientLayout), new Thickness(14));
        var catalogGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("0.76*,1.24*"), ColumnSpacing = 12, RowSpacing = 8 };
        Grid.SetColumn(itemViews, 0); catalogGrid.Children.Add(itemViews); Grid.SetColumn(detailPanel, 1); catalogGrid.Children.Add(detailPanel);
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 9 };
        Grid.SetColumn(search, 0); searchRow.Children.Add(search);
        var editionTag = new Border { Child = T("CATÁLOGO  ·  " + edition, 10, "#57e3e8", true), Background = B("#0a3041"), BorderBrush = B("#1d6478"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(11, 8), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(editionTag, 1); searchRow.Children.Add(editionTag);
        var countFilters = new StackPanel { Spacing = 6 };
        countFilters.Children.Add(count);
        countFilters.Children.Add(categoryFilters);
        foreach (var (_, filterButton) in categoryButtons) filterButton.Margin = new Thickness(0, 0, 6, 5);
        var galleryHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 2) };
        var galleryNote = T("▧  Iconos ilustrativos de referencia, no son capturas oficiales · verifica el código y blueprint antes de entregar", 11, muted);
        galleryNote.Margin = new Thickness(8, 4);
        var viewActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        viewActions.Children.Add(listViewButton); viewActions.Children.Add(iconViewButton);
        Grid.SetColumn(galleryNote, 0); galleryHeader.Children.Add(galleryNote); Grid.SetColumn(viewActions, 1); galleryHeader.Children.Add(viewActions);
        var catalogPanel = Box(Stack(T("01  ·  Catálogo local", 17, bold: true), T("Busca por nombre, categoría, código o blueprint.", 12, muted), searchRow, countFilters, galleryHeader, catalogGrid), new Thickness(14));

        var stepper = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*,Auto,*"), Margin = new Thickness(0, 1, 0, 2) };
        Control Step(string number, string label, bool active)
        {
            var circle = new Border { Child = T(number, 11, active ? "#06111c" : "#b0c5d2", true), Width = 25, Height = 25, CornerRadius = new CornerRadius(13), Background = active ? B("#35e6ea") : B("#193245"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(circle); row.Children.Add(T(label, 12, active ? text : muted, true));
            return new Border { Child = row, Background = B(active ? "#0b3042" : "#091d2b"), BorderBrush = B(active ? "#28768a" : "#17374b"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(20), Padding = new Thickness(10, 7) };
        }
        stepper.Children.Add(Step("1", "Catálogo", true));
        var divider1 = new Border { Height = 1, Background = B("#25536a"), Width = 24, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(divider1, 1); stepper.Children.Add(divider1);
        var step2 = Step("2", "Destinatarios y cantidad", false); Grid.SetColumn(step2, 2); stepper.Children.Add(step2);
        var divider2 = new Border { Height = 1, Background = B("#25536a"), Width = 24, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(divider2, 3); stepper.Children.Add(divider2);
        var step3 = Step("3", "Revisar", false); Grid.SetColumn(step3, 4); stepper.Children.Add(step3);

        var review = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var reviewItem = Stack(reviewItemTitle, preview); reviewItem.Spacing = 5;
        review.Children.Add(reviewItem);
        var reset = Btn("Restablecer", () =>
        {
            deliveryTargetAccounts.Clear(); itemQuery = ""; selectedItemPath = null; deliveryCategoryFilter = "Todas";
            quantityDraft = "1"; qualityDraft = "0"; qty.Text = quantityDraft; quality.Text = qualityDraft;
            asBlueprint.IsChecked = false; numeric.IsChecked = false; search.Text = ""; Filter(); RestoreTargets();
        });
        Grid.SetColumn(reset, 1); review.Children.Add(reset);
        var confirmDelivery = AsyncBtn("Revisar entrega…", async () =>
        {
            _ = Build();
            var targets = SelectedTargets();
            var item = chosen!;
            int amount = int.Parse(qty.Text!);
            var deliveries = targets.Select(target => (Target: target with { }, Command: Commands.Give(target, item, edition, amount,
                item.SupportsQuality ? decimal.Parse(quality.Text!.Replace(',', '.'), CultureInfo.InvariantCulture) : 0,
                asBlueprint.IsChecked == true, numeric.IsChecked == true))).ToList();
            var recipientDetails = string.Join("\n", targets.Select(t => $"• {t.Name} · ID {t.CharacterId}"));
            await SendDeliveryBatch(deliveries, $"Ítem: {item.Name}\nDestinatarios ({targets.Count}):\n{recipientDetails}\nCantidad por jugador: {amount} · Calidad enviada a ARK: {(item.SupportsQuality ? quality.Text + " (rareza calculada por ARK)" : "0 (no aplica)")}\nTipo: {(asBlueprint.IsChecked == true ? "Plano" : "Objeto")}\n{item.Notes}");
        }, true, true);
        confirmDelivery.Padding = new Thickness(15, 10);
        Grid.SetColumn(confirmDelivery, 2); review.Children.Add(confirmDelivery);
        var reviewCard = new Border { Child = review, Background = B("#0a2435"), BorderBrush = B("#2a7287"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14) };

        var page = new StackPanel { Spacing = 9 };
        var heading = Stack(T("Entregar ítem", 24, text, true), T("Encuentra un objeto, elige a quién entregarlo y revisa antes de enviar.", 13, muted)); heading.Spacing = 3;
        page.Children.Add(heading); page.Children.Add(stepper); page.Children.Add(catalogPanel); page.Children.Add(recipientCard); page.Children.Add(reviewCard);
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }
}
