using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ArkManager;

public partial class MainWindow
{
    static string IdentityScopeKey(string serverId, string worldName) => string.IsNullOrWhiteSpace(worldName)
        ? serverId : serverId + "::world::" + Uri.EscapeDataString(worldName.Trim().ToLowerInvariant());
    static bool IsValidWorldName(string value) => value.Trim().Length is > 0 and <= 64
        && Regex.IsMatch(value.Trim(), @"^[\p{L}\p{N}_. -]+$");

    sealed record IdentityListItem(CharacterIdentityRecord Identity, OnlinePlayer? Player)
    {
        public override string ToString() => $"{Identity.CharacterName}  ·  {Identity.AccountId}  ·  {Identity.PlayerDataId}  ·  {(Player == null ? "guardado" : "conectado")}";
    }

    bool SaveIdentityRecord(string serverId, CharacterIdentityRecord identity)
    {
        var mappings = state.CharacterIdentities;
        if (!mappings.TryGetValue(serverId, out var records)) mappings[serverId] = records = new(StringComparer.Ordinal);
        var hadOld = records.TryGetValue(identity.AccountId, out var old);
        records[identity.AccountId] = identity;
        if (Persist()) return true;
        if (hadOld) records[identity.AccountId] = old!;
        else records.Remove(identity.AccountId);
        if (records.Count == 0) mappings.Remove(serverId);
        return false;
    }

    Control IdentityPage()
    {
        var serverProfile = connectedProfile ?? state.Profiles.FirstOrDefault(p => p.Id == state.SelectedId);
        string serverId = serverProfile?.Id ?? state.SelectedId;
        string serverName = connectedProfile?.Name ?? state.Selected?.Name ?? "perfil actual";
        string activeWorld = serverProfile?.WorldName ?? "";
        if (serverProfile != null)
        {
            serverProfile.KnownWorlds ??= [];
            if (string.IsNullOrWhiteSpace(activeWorld) && state.CharacterIdentities.TryGetValue(serverId, out var legacyRows))
            {
                var inferred = legacyRows.Values.Select(r => Path.GetFileNameWithoutExtension(r.ArchiveName)).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (inferred.Length == 1 && IsValidWorldName(inferred[0]))
                {
                    activeWorld = inferred[0]; serverProfile.WorldName = activeWorld;
                    if (!serverProfile.KnownWorlds.Contains(activeWorld, StringComparer.OrdinalIgnoreCase)) serverProfile.KnownWorlds.Add(activeWorld);
                    var scope = IdentityScopeKey(serverId, activeWorld);
                    if (!state.CharacterIdentities.ContainsKey(scope)) state.CharacterIdentities[scope] = new(legacyRows, StringComparer.Ordinal);
                    Persist();
                }
            }
        }
        var worldPicker = new ComboBox { IsEditable = true, ItemsSource = serverProfile?.KnownWorlds?.OrderBy(w => w, StringComparer.OrdinalIgnoreCase).ToArray() ?? [], Text = activeWorld, HorizontalAlignment = HorizontalAlignment.Stretch };
        var manualAccount = Input(SelectedPlayer?.AccountId, "SteamID64 o ID EOS exacto");
        var accountHint = T("SteamID64 abre Steam directamente. Para EOS/Epic puedes guardar el nombre visible o un enlace.", 11, muted);
        var externalDisplayName = Input(placeholder: "Nombre visible en Epic o Steam (opcional)");
        var externalProfileUrl = Input(placeholder: "https://… enlace directo al perfil (opcional)");
        var accountEntry = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        accountEntry.Children.Add(manualAccount);
        var steamButton = Btn("Abrir perfil ↗", () => OpenAccountProfile(manualAccount.Text ?? "", externalProfileUrl.Text ?? ""));
        steamButton.Padding = new Thickness(11, 7); steamButton.MinHeight = 38;
        Grid.SetColumn(steamButton, 1); accountEntry.Children.Add(steamButton);
        void UpdateAccountHint()
        {
            accountHint.Text = Regex.IsMatch(manualAccount.Text?.Trim() ?? "", @"^7656119\d{10}$")
                ? "SteamID64 detectado: «Abrir perfil» llevará a su perfil de Steam."
                : "ID EOS/otro: guarda el nombre o enlace público para identificar y abrir el perfil.";
        }
        manualAccount.TextChanged += (_, _) =>
        {
            UpdateAccountHint();
            LoadExternalProfile(manualAccount.Text?.Trim() ?? "");
        };
        var manualName = Input(SelectedPlayer?.Name, "Nombre del personaje (opcional)");
        var manualId = Input(SelectedPlayer?.CharacterId?.ToString(CultureInfo.InvariantCulture), "PlayerDataID");
        var confirmCurrent = new CheckBox { Content = "Confirmo este ID para el personaje actual y quiero recordarlo." };
        var status = T("Selecciona un perfil guardado o introduce una cuenta.", 13, muted);
        var search = Input(placeholder: "Filtrar por nombre, SteamID o PlayerDataID");
        var list = new ListBox { Height = 118, MinHeight = 88, MaxHeight = 140, Background = B(field), FontSize = 13 };
        CharacterIdentityRecord? selected = null;
        var importStatus = T("Sin RAR cargado para este mundo. Elige o importa un mundo para empezar.", 13, muted);
        var accountStatus = T("Selecciona un perfil o introduce una cuenta.", 12, muted);
        Button importButton = null!;
        Button clearRarButton = null!;
        var emptyRecords = new Dictionary<string, CharacterIdentityRecord>(StringComparer.Ordinal);

        string ScopeKey() => IdentityScopeKey(serverId, activeWorld);
        Dictionary<string, CharacterIdentityRecord> CurrentRecords() => state.CharacterIdentities.TryGetValue(ScopeKey(), out var rows) ? rows ?? emptyRecords : emptyRecords;
        void LoadExternalProfile(string account)
        {
            if (state.ExternalProfiles.TryGetValue(serverId, out var profiles) && profiles.TryGetValue(account, out var savedProfile))
            { externalDisplayName.Text = savedProfile.DisplayName; externalProfileUrl.Text = savedProfile.ProfileUrl; }
            else { externalDisplayName.Text = ""; externalProfileUrl.Text = ""; }
        }
        UpdateAccountHint();
        void SaveExternalProfile()
        {
            var account = manualAccount.Text?.Trim() ?? "";
            if (!Regex.IsMatch(account, "^[A-Za-z0-9]{1,64}$")) { accountStatus.Text = "Escribe primero el ID exacto de la cuenta."; return; }
            var displayName = externalDisplayName.Text?.Trim() ?? "";
            var profileUrl = externalProfileUrl.Text?.Trim() ?? "";
            if (displayName.Length > 80) { accountStatus.Text = "El nombre externo no puede superar 80 caracteres."; return; }
            if (profileUrl.Length > 2048 || (profileUrl.Length > 0 && (!Uri.TryCreate(profileUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))))
            { accountStatus.Text = "El enlace debe ser una dirección http:// o https:// válida de hasta 2048 caracteres."; return; }
            bool hadOldMap = state.ExternalProfiles.TryGetValue(serverId, out var profiles);
            profiles ??= state.ExternalProfiles[serverId] = new(StringComparer.Ordinal);
            bool hadOld = profiles.TryGetValue(account, out var oldProfile);
            if (displayName.Length == 0 && profileUrl.Length == 0) profiles.Remove(account);
            else profiles[account] = new ExternalAccountProfile { DisplayName = displayName, ProfileUrl = profileUrl };
            if (!Persist())
            {
                if (hadOld) profiles[account] = oldProfile!; else profiles.Remove(account);
                if (!hadOldMap && profiles.Count == 0) state.ExternalProfiles.Remove(serverId);
                return;
            }
            accountStatus.Text = displayName.Length == 0 && profileUrl.Length == 0 ? "Perfil externo quitado; el ID de personaje no cambió." : "Perfil externo guardado para esta cuenta.";
            RefreshList(); Notify(accountStatus.Text);
        }
        async void CopyExternalDisplayName()
        {
            var value = externalDisplayName.Text?.Trim() ?? "";
            if (value.Length == 0) { Notify("Escribe primero el nombre visible de Epic."); return; }
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) { Notify("No está disponible el portapapeles en este equipo."); return; }
            await clipboard.SetTextAsync(value);
            Notify("Nombre copiado. Búscalo en Epic Games Launcher → Amigos → Agregar amigo.");
        }
        LoadExternalProfile(manualAccount.Text?.Trim() ?? "");
        void RefreshList()
        {
            var query = (search.Text ?? "").Trim();
            list.ItemsSource = CurrentRecords().Values
                .Where(r => query.Length == 0 || (r.CharacterName + " " + r.AccountId + " " + r.PlayerDataId).Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.CharacterName, StringComparer.OrdinalIgnoreCase)
                .Select(r => new IdentityListItem(r, players.FirstOrDefault(p => p.AccountId == r.AccountId)))
                .ToArray();
        }
        void UpdateImportStatus()
        {
            var imports = CurrentRecords().Values.Where(r => !string.IsNullOrWhiteSpace(r.ArchiveName)).ToArray();
            if (imports.Length > 0)
            {
                var latestImport = imports.Max(r => r.ImportedAt ?? r.UpdatedAt).ToLocalTime();
                importStatus.Text = $"✓ Perfiles guardados para {activeWorld}: {imports.Length}. Archivo: {imports[0].ArchiveName}. Última carga: {latestImport:g}.";
                importStatus.Foreground = B("#25c866");
            }
            else
            {
                importStatus.Text = string.IsNullOrWhiteSpace(activeWorld)
                    ? "Sin RAR cargado. Elige un mundo y carga sus perfiles." : $"Sin RAR cargado para {activeWorld}. Importa los perfiles de este mundo.";
                importStatus.Foreground = B(muted);
            }
            if (clearRarButton != null) clearRarButton.IsEnabled = imports.Length > 0;
        }
        bool CommitWorld(string world)
        {
            world = world.Trim();
            if (!IsValidWorldName(world)) { status.Text = "Escribe el nombre del mundo/mapa (hasta 64 letras, números, espacios, puntos, guiones o guion bajo)."; return false; }
            var profile = state.Profiles.FirstOrDefault(p => p.Id == serverId);
            if (profile == null) { status.Text = "Selecciona o crea un perfil de servidor primero."; return false; }
            var oldWorld = profile.WorldName;
            var oldWorlds = profile.KnownWorlds?.ToList() ?? [];
            profile.WorldName = world;
            profile.KnownWorlds ??= [];
            if (!profile.KnownWorlds.Contains(world, StringComparer.OrdinalIgnoreCase)) profile.KnownWorlds.Add(world);
            if (!Persist())
            {
                profile.WorldName = oldWorld; profile.KnownWorlds = oldWorlds;
                status.Text = "No se pudo guardar la selección del mundo."; return false;
            }
            activeWorld = world;
            if (connectedProfile?.Id == serverId) connectedProfile.WorldName = world;
            worldPicker.ItemsSource = profile.KnownWorlds.OrderBy(w => w, StringComparer.OrdinalIgnoreCase).ToArray();
            worldPicker.Text = world;
            foreach (var player in players)
            {
                if (CurrentRecords().TryGetValue(player.AccountId, out var saved))
                { player.CharacterId = saved.PlayerDataId; player.CharacterName = saved.CharacterName; player.IdentitySource = saved.Source; }
                else { player.CharacterId = null; player.CharacterName = ""; player.IdentitySource = ""; }
                player.CharacterIdVerified = false;
            }
            selected = null; list.SelectedItem = null; manualId.Text = ""; manualName.Text = ""; confirmCurrent.IsChecked = false;
            RefreshList(); UpdateImportStatus(); UpdateLive();
            status.Text = $"Mundo activo: {world}. Sus IDs se guardan separados de los demás mundos.";
            Notify(status.Text);
            return true;
        }
        void LoadSelected(IdentityListItem? item)
        {
            selected = item?.Identity;
            if (selected == null) return;
            manualAccount.Text = selected.AccountId;
            manualName.Text = selected.CharacterName;
            LoadExternalProfile(selected.AccountId);
            manualId.Text = selected.PlayerDataId.ToString(CultureInfo.InvariantCulture);
            confirmCurrent.IsChecked = false;
            var online = players.FirstOrDefault(p => p.AccountId == selected.AccountId);
            status.Text = $"{(online == null ? "Sin conexión RCON" : "Conectado ahora")}. ID {selected.PlayerDataId} leído de {(selected.Source == "archive" ? "perfil guardado" : "edición manual")}; "
                + (selected.IdentityConfirmed ? $"confirmado y recordado {selected.IdentityConfirmedAt?.ToLocalTime():g}." : $"guardado {selected.UpdatedAt.ToLocalTime():g}; falta confirmarlo una vez.");
        }
        list.ItemTemplate = new FuncDataTemplate<IdentityListItem>((item, _) =>
        {
            if (item == null) return new Border();
            var title = T(string.IsNullOrWhiteSpace(item.Identity.CharacterName) ? "Nombre no disponible" : item.Identity.CharacterName, 14, bold: true);
            var profileDate = item.Identity.ProfileModifiedAt.HasValue ? $" · perfil: {item.Identity.ProfileModifiedAt.Value.ToLocalTime():g}" : "";
            var rconName = item.Player == null ? "RCON: desconectado" : $"RCON: {item.Player.Name} (conectado; cuenta coincide)";
            var archivedId = item.Identity.ArchivePlayerDataId.HasValue && item.Identity.ArchivePlayerDataId != item.Identity.PlayerDataId
                ? $"   ·   PlayerDataID original del RAR: {item.Identity.ArchivePlayerDataId}" : "";
            var accountType = Regex.IsMatch(item.Identity.AccountId, @"^7656119\d{10}$") ? "SteamID64" : "ID EOS/otro";
            var externalProfile = state.ExternalProfiles.TryGetValue(serverId, out var savedExternalProfiles)
                && savedExternalProfiles.TryGetValue(item.Identity.AccountId, out var external)
                && (!string.IsNullOrWhiteSpace(external.DisplayName) || !string.IsNullOrWhiteSpace(external.ProfileUrl))
                ? $"\nPerfil externo: {external.DisplayName} {external.ProfileUrl}" : "";
            var details = T($"Cuenta ({accountType}): {item.Identity.AccountId}   ·   PlayerDataID: {item.Identity.PlayerDataId}{archivedId}{externalProfile}\nPersonaje: {item.Identity.CharacterName}   ·   {rconName}\nOrigen: {(item.Identity.Source == "archive" ? "RAR" : "Manual")}{profileDate}", 12, muted);
            return new Border { Child = Stack(title, details), Padding = new Thickness(10), Margin = new Thickness(3, 2), Background = B(field), BorderBrush = B(line), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        });
        list.SelectionChanged += (_, _) => LoadSelected(list.SelectedItem as IdentityListItem);
        search.TextChanged += (_, _) => RefreshList();

        void SaveManual()
        {
            var account = manualAccount.Text?.Trim() ?? "";
            var name = manualName.Text?.Trim() ?? "";
            if (!Regex.IsMatch(account, "^[A-Za-z0-9]{1,64}$")) { status.Text = "Escribe el ID exacto de la cuenta (Steam/EOS), sin espacios."; return; }
            if (!uint.TryParse(manualId.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
            { status.Text = "PlayerDataID debe ser un entero positivo de hasta 32 bits."; return; }
            var live = players.FirstOrDefault(p => p.AccountId == account);
            if (confirmCurrent.IsChecked == true && live == null)
            { status.Text = "No se confirmó: esa cuenta no está conectada por RCON. Se puede guardar el ID como pendiente."; return; }
            CharacterIdentityRecord? previous = selected;
            if (previous == null && CurrentRecords().TryGetValue(account, out var existingRecord)) previous = existingRecord;
            uint? archiveId = previous?.ArchivePlayerDataId ?? (previous?.Source == "archive" ? previous.PlayerDataId : null);
            var archiveName = !string.IsNullOrWhiteSpace(previous?.ArchiveCharacterName) ? previous!.ArchiveCharacterName
                : previous?.Source == "archive" ? previous.CharacterName : "";
            var manualCharacterName = string.IsNullOrWhiteSpace(name) ? previous?.ManualCharacterName ?? "" : name;
            var record = new CharacterIdentityRecord
            {
                AccountId = account, CharacterName = string.IsNullOrWhiteSpace(manualCharacterName) ? archiveName : manualCharacterName,
                PlayerDataId = id, ArchivePlayerDataId = archiveId, ArchiveCharacterName = archiveName,
                ManualPlayerDataId = id, ManualCharacterName = manualCharacterName,
                Source = "manual", IdentityConfirmed = confirmCurrent.IsChecked == true,
                IdentityConfirmedAt = confirmCurrent.IsChecked == true ? DateTimeOffset.UtcNow : null,
                UpdatedAt = DateTimeOffset.UtcNow,
                ArchiveName = previous?.ArchiveName ?? "", ImportedAt = previous?.ImportedAt, ProfileModifiedAt = previous?.ProfileModifiedAt
            };
            if (!SaveIdentityRecord(ScopeKey(), record)) { status.Text = "No se guardó. Revisa el acceso a la configuración local."; return; }
            if (live != null)
            {
                live.CharacterId = id; live.CharacterName = record.CharacterName; live.IdentitySource = "manual";
                live.CharacterIdVerified = confirmCurrent.IsChecked == true;
                UpdateLive();
            }
            selected = record;
            status.Text = confirmCurrent.IsChecked == true
                ? "ID confirmado y recordado para este servidor, mapa y cuenta. Se volverá a pedir si cambia la identidad."
                : "ID manual guardado como pendiente. Confírmalo una vez antes de usarlo en entregas o teletransportes.";
            RefreshList();
            Notify(confirmCurrent.IsChecked == true ? "ID confirmado y recordado para este servidor y mapa." : "ID manual guardado; falta confirmarlo.");
        }
        var saveManual = Btn("Guardar ID manual", SaveManual, true);
        var clear = Btn("Limpiar ID", () =>
        {
            var account = manualAccount.Text?.Trim() ?? "";
            if (!Regex.IsMatch(account, "^[A-Za-z0-9]{1,64}$")) { status.Text = "Selecciona un perfil guardado o escribe un ID de cuenta válido para limpiarlo."; return; }
            if (state.CharacterIdentities.TryGetValue(ScopeKey(), out var records) && records.TryGetValue(account, out var old))
            {
                var originalRecord = old;
                var updatedRecord = old.Copy();
                var archiveId = updatedRecord.ArchivePlayerDataId ?? (updatedRecord.Source == "archive" ? updatedRecord.PlayerDataId : null);
                var archiveName = !string.IsNullOrWhiteSpace(updatedRecord.ArchiveCharacterName) ? updatedRecord.ArchiveCharacterName : updatedRecord.Source == "archive" ? updatedRecord.CharacterName : "";
                if (archiveId.HasValue)
                {
                    updatedRecord.PlayerDataId = archiveId.Value; updatedRecord.CharacterName = archiveName;
                    updatedRecord.ManualPlayerDataId = null; updatedRecord.ManualCharacterName = ""; updatedRecord.Source = "archive";
                    updatedRecord.IdentityConfirmed = false; updatedRecord.IdentityConfirmedAt = null;
                    records[account] = updatedRecord;
                }
                else records.Remove(account);
                if (records.Count == 0) state.CharacterIdentities.Remove(ScopeKey());
                if (!Persist())
                {
                    if (!state.CharacterIdentities.TryGetValue(ScopeKey(), out records)) state.CharacterIdentities[ScopeKey()] = records = new(StringComparer.Ordinal);
                    records[account] = originalRecord;
                    status.Text = "No se pudo guardar el cambio."; return;
                }
            }
            var online = players.FirstOrDefault(p => p.AccountId == account);
            if (online != null)
            {
                if (state.CharacterIdentities.TryGetValue(ScopeKey(), out var currentRecords) && currentRecords.TryGetValue(account, out var restored))
                { online.CharacterId = restored.PlayerDataId; online.CharacterIdVerified = restored.IdentityConfirmed && string.Equals(restored.CharacterName, online.Name, StringComparison.OrdinalIgnoreCase); online.CharacterName = restored.CharacterName; online.IdentitySource = restored.Source; }
                else { online.CharacterId = null; online.CharacterIdVerified = false; online.CharacterName = ""; online.IdentitySource = ""; }
                UpdateLive();
            }
            selected = null; list.SelectedItem = null; manualId.Text = ""; manualName.Text = ""; confirmCurrent.IsChecked = false;
            status.Text = "ID manual limpiado. Si existe en el RAR, el perfil original sigue guardado abajo."; RefreshList();
        }, danger: true);

        async Task ImportRar(string path)
        {
            importButton.IsEnabled = false;
            importStatus.Text = "Leyendo perfiles del RAR…";
            try
            {
                var result = await Task.Run(() => ArkProfileReader.ReadRar(path));
                var detectedWorlds = result.DetectedWorlds;
                var requestedWorld = worldPicker.Text?.Trim() ?? "";
                string importWorld;
                if (detectedWorlds.Count == 1) importWorld = detectedWorlds[0];
                else if (detectedWorlds.Count > 1)
                {
                    importWorld = detectedWorlds.FirstOrDefault(w => string.Equals(w, requestedWorld, StringComparison.OrdinalIgnoreCase)) ?? "";
                    if (importWorld.Length == 0)
                    {
                        importStatus.Text = $"El RAR contiene varios mundos ({string.Join(", ", detectedWorlds)}). Selecciona uno en Mundo/mapa y vuelve a importarlo.";
                        importStatus.Foreground = B("#ffb020"); worldPicker.ItemsSource = detectedWorlds.ToArray(); return;
                    }
                }
                else importWorld = IsValidWorldName(requestedWorld) ? requestedWorld : Path.GetFileNameWithoutExtension(path);
                var scopedProfiles = result.Profiles.Where(p => string.IsNullOrWhiteSpace(p.WorldName)
                    ? detectedWorlds.Count <= 1
                    : string.Equals(p.WorldName, importWorld, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (scopedProfiles.Length == 0)
                {
                    importStatus.Text = $"No se pudo identificar qué perfiles pertenecen a {importWorld}. Se detectaron varios mundos y el RAR no separa sus perfiles en carpetas de mapa. Importa un RAR de un solo mundo o uno organizado por carpetas de mapa.";
                    importStatus.Foreground = B("#ffb020"); return;
                }
                if (!CommitWorld(importWorld)) return;
                var scopeKey = ScopeKey();
                var old = state.CharacterIdentities.TryGetValue(scopeKey, out var existing)
                    ? new Dictionary<string, CharacterIdentityRecord>(existing, StringComparer.Ordinal)
                    : new Dictionary<string, CharacterIdentityRecord>(StringComparer.Ordinal);
                if (!state.CharacterIdentities.ContainsKey(scopeKey)) state.CharacterIdentities[scopeKey] = new(StringComparer.Ordinal);
                int imported = 0, preservedManual = 0;
                foreach (var profile in scopedProfiles)
                {
                    var rows = state.CharacterIdentities[scopeKey];
                    rows.TryGetValue(profile.AccountId, out var existingRow);
                    var manualId = existingRow?.ManualPlayerDataId ?? (existingRow?.Source == "manual" ? existingRow.PlayerDataId : null);
                    var manualCharacterName = existingRow?.ManualPlayerDataId.HasValue == true
                        ? existingRow.ManualCharacterName : existingRow?.Source == "manual" ? existingRow.CharacterName : "";
                    var finalCharacterName = manualId.HasValue && !string.IsNullOrWhiteSpace(manualCharacterName) ? manualCharacterName : profile.CharacterName;
                    var finalPlayerDataId = manualId ?? profile.PlayerDataId;
                    bool keepConfirmation = existingRow?.IdentityConfirmed == true
                        && existingRow.PlayerDataId == finalPlayerDataId
                        && string.Equals(existingRow.CharacterName, finalCharacterName, StringComparison.OrdinalIgnoreCase);
                    if (manualId.HasValue) preservedManual++;
                    rows[profile.AccountId] = new CharacterIdentityRecord
                    {
                        AccountId = profile.AccountId,
                        CharacterName = finalCharacterName,
                        PlayerDataId = finalPlayerDataId, ArchivePlayerDataId = profile.PlayerDataId,
                        ArchiveCharacterName = profile.CharacterName, ManualPlayerDataId = manualId,
                        ManualCharacterName = manualCharacterName, Source = manualId.HasValue ? "manual" : "archive",
                        IdentityConfirmed = keepConfirmation,
                        IdentityConfirmedAt = keepConfirmation ? existingRow!.IdentityConfirmedAt : null,
                        UpdatedAt = manualId.HasValue ? existingRow!.UpdatedAt : DateTimeOffset.UtcNow,
                        ImportedAt = DateTimeOffset.UtcNow, ProfileModifiedAt = profile.ModifiedAt, ArchiveName = result.ArchiveName
                    };
                    if (!manualId.HasValue) imported++;
                }
                if (!Persist())
                {
                    if (old.Count == 0) state.CharacterIdentities.Remove(scopeKey); else state.CharacterIdentities[scopeKey] = old;
                    importStatus.Text = "No se guardó la importación; comprueba el acceso a ajustes."; return;
                }
                foreach (var online in players)
                    if (state.CharacterIdentities[scopeKey].TryGetValue(online.AccountId, out var saved))
                    {
                        online.CharacterId = saved.PlayerDataId; online.CharacterName = saved.CharacterName; online.IdentitySource = saved.Source;
                        online.CharacterIdVerified = saved.IdentityConfirmed && string.Equals(saved.CharacterName, online.Name, StringComparison.OrdinalIgnoreCase);
                    }
                UpdateLive(); RefreshList();
                importStatus.Text = $"Importación guardada para {importWorld}: {imported} perfiles nuevos/actualizados; {preservedManual} IDs manuales conservados; {result.Skipped} perfiles omitidos. Archivo: {result.ArchiveName}.";
                importStatus.Foreground = B("#25c866"); UpdateImportStatus();
                Notify($"Perfiles importados: {imported}. Los IDs quedan guardados en este equipo.");
            }
            catch (Exception ex)
            { importStatus.Text = "No se pudo importar el RAR: " + ex.Message; importStatus.Foreground = B("#ff6b72"); }
            finally { importButton.IsEnabled = true; }
        }
        async Task ImportRarFromPicker()
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider == null || !provider.CanOpen) { importStatus.Text = "No está disponible el selector de archivos en este equipo."; return; }
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Selecciona el RAR de perfiles del mundo elegido", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Archivo RAR") { Patterns = ["*.rar"] }]
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) { importStatus.Text = "El archivo seleccionado no tiene una ruta local accesible."; return; }
            await ImportRar(path);
        }
        async void ClearImportedRar()
        {
            var current = CurrentRecords();
            var archiveRows = current.Values.Where(r => !string.IsNullOrWhiteSpace(r.ArchiveName) || r.ArchivePlayerDataId.HasValue || r.Source == "archive").ToArray();
            if (archiveRows.Length == 0) { importStatus.Text = "Sin RAR cargado. No quedan perfiles importados en esta app."; importStatus.Foreground = B(muted); clearRarButton.IsEnabled = false; return; }
            var dialog = Dialog("Quitar RAR cargado", 560, 280);
            var confirm = new CheckBox { Content = "Confirmo que quiero quitar los perfiles importados de este servidor y mundo." };
            var remove = Btn("Quitar perfiles del RAR", () => { if (confirm.IsChecked == true) dialog.Close(true); }, danger: true);
            remove.IsEnabled = false;
            confirm.IsCheckedChanged += (_, _) => remove.IsEnabled = confirm.IsChecked == true;
            dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(
                T($"Se quitarán {archiveRows.Length} perfiles importados de «{serverName}» · «{activeWorld}».", 17, bold: true),
                T("Los IDs escritos manualmente se conservarán. El archivo .rar original no se borra de tu carpeta.", 13, muted),
                confirm, Row(remove, Btn("Cancelar", () => dialog.Close(false)))) };
            if (await dialog.ShowDialog<bool>(this) != true) return;
            var original = current.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), StringComparer.Ordinal);
            foreach (var old in archiveRows)
            {
                var replacement = old.Copy();
                var manualId = replacement.ManualPlayerDataId ?? (replacement.Source == "manual" ? replacement.PlayerDataId : null);
                if (manualId.HasValue)
                {
                    replacement.PlayerDataId = manualId.Value;
                    if (!string.IsNullOrWhiteSpace(replacement.ManualCharacterName)) replacement.CharacterName = replacement.ManualCharacterName;
                    replacement.Source = "manual"; replacement.ManualPlayerDataId = manualId;
                    replacement.ArchivePlayerDataId = null; replacement.ArchiveCharacterName = ""; replacement.ArchiveName = "";
                    replacement.ImportedAt = null; replacement.ProfileModifiedAt = null;
                    current[replacement.AccountId] = replacement;
                }
                else current.Remove(replacement.AccountId);
            }
            if (current.Count == 0) state.CharacterIdentities.Remove(ScopeKey());
            if (!Persist())
            {
                state.CharacterIdentities[ScopeKey()] = original;
                importStatus.Text = "No se pudo quitar la importación; no se guardaron los cambios."; importStatus.Foreground = B("#ff6b72"); return;
            }
            foreach (var player in players)
            {
                if (CurrentRecords().TryGetValue(player.AccountId, out var saved))
                { player.CharacterId = saved.PlayerDataId; player.CharacterName = saved.CharacterName; player.IdentitySource = saved.Source; player.CharacterIdVerified = saved.IdentityConfirmed && string.Equals(saved.CharacterName, player.Name, StringComparison.OrdinalIgnoreCase); }
                else { player.CharacterId = null; player.CharacterName = ""; player.IdentitySource = ""; player.CharacterIdVerified = false; }
            }
            UpdateLive(); RefreshList();
            selected = null; manualId.Text = ""; manualName.Text = ""; confirmCurrent.IsChecked = false;
            UpdateImportStatus();
            status.Text = $"RAR quitado del mundo {activeWorld}. Los IDs manuales se conservaron.";
            Notify("Perfiles importados quitados de esta app. El .rar original no se borró.");
        }
        importButton = Btn("Elegir archivo RAR…", () => _ = ImportRarFromPicker(), true);
        clearRarButton = Btn("Quitar RAR cargado", ClearImportedRar, false, true);
        clearRarButton.IsEnabled = CurrentRecords().Values.Any(r => !string.IsNullOrWhiteSpace(r.ArchiveName));
        worldPicker.SelectionChanged += (_, _) =>
        {
            if (worldPicker.SelectedItem != null) worldPicker.Text = worldPicker.SelectedItem.ToString();
        };
        var drop = new Border
        {
            Child = Stack(T("2 · Importa el RAR de perfiles", 17, bold: true), T("Arrástralo aquí o selecciónalo. Funciona con cualquier mapa. Se leen solo los .arkprofile; los guardados del mapa y los datos de tribu se ignoran. Si el RAR contiene varios mundos, selecciona uno antes de importarlo.", 13, muted), Row(importButton, clearRarButton), importStatus),
            Padding = new Thickness(18), Background = B(field), BorderBrush = B(state.Accent), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12)
        };
        DragDrop.SetAllowDrop(drop, true);
        DragDrop.AddDragOverHandler(drop, (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles();
            e.DragEffects = files?.Any(f => f.TryGetLocalPath()?.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) == true) == true ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        DragDrop.AddDropHandler(drop, async (_, e) =>
        {
            var path = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => p?.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) == true);
            if (path != null) await ImportRar(path);
            else importStatus.Text = "Suelta un archivo .rar, no una carpeta ni un .arkprofile suelto.";
            e.Handled = true;
        });
        var profilesCard = Box(Stack(T("3–4 · Perfiles, cuenta y perfil público", 17, bold: true),
            T("Busca y selecciona una persona. Sus datos cargan en los campos; cuenta, nombre y enlace se guardan aparte del ID del personaje.", 12, muted),
            search, list,
            T("Servidor: «" + serverName + "» · Mundo: «" + (string.IsNullOrWhiteSpace(activeWorld) ? "sin seleccionar" : activeWorld) + "».", 11, muted),
            T("Cuenta y perfil público", 14, state.Accent, true),
            T("SteamID64 o ID EOS", 12, muted), accountEntry, accountHint,
            T("Nombre visible (Epic/EOS o Steam)", 12, muted), externalDisplayName,
            T("Enlace directo al perfil (opcional)", 12, muted), externalProfileUrl,
            Row(Btn("Guardar perfil", SaveExternalProfile, true), Btn("Copiar nombre Epic", CopyExternalDisplayName)), accountStatus));
        var characterCard = Box(Stack(T("5 · Personaje de ARK", 17, bold: true),
            T("El PlayerDataID pertenece al personaje del mapa seleccionado. Antes de entregar objetos, confirma que sea el personaje actual.", 13, muted),
            T("Nombre del personaje", 12, muted), manualName, T("PlayerDataID", 12, muted), manualId, confirmCurrent,
            Row(saveManual, clear), status));
        var actions = AsyncBtn("Actualizar jugadores RCON", async () => { await RefreshPlayersClicked(); RefreshList(); }, true);
        RefreshList();
        UpdateImportStatus();
        var worldCard = Box(Stack(T("1 · Mundo / mapa actual", 17, bold: true), T("Los IDs se separan por servidor y mundo.", 13, muted),
            T("Mapa seleccionado", 12, muted), Row(worldPicker, Btn("Usar mundo", () => CommitWorld(worldPicker.Text ?? ""), true)), actions));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*"), RowDefinitions = new RowDefinitions("Auto,16,Auto"), HorizontalAlignment = HorizontalAlignment.Stretch };
        Control[] panels = [worldCard, drop, profilesCard, characterCard];
        for (int i = 0; i < panels.Length; i++) grid.Children.Add(panels[i]);
        bool? lastGridWide = null;
        void LayoutGrid(double width)
        {
            bool wide = width >= 780;
            if (lastGridWide == wide) return;
            lastGridWide = wide;
            grid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,16,*" : "*");
            grid.RowDefinitions = new RowDefinitions(wide ? "Auto,16,Auto" : "Auto,14,Auto,14,Auto,14,Auto");
            (int row, int column)[] positions = wide
                ? [(0, 0), (0, 2), (2, 0), (2, 2)]
                : [(0, 0), (2, 0), (4, 0), (6, 0)];
            for (int i = 0; i < panels.Length; i++)
            { Grid.SetRow(panels[i], positions[i].row); Grid.SetColumn(panels[i], positions[i].column); }
        }
        grid.SizeChanged += (_, e) => LayoutGrid(e.NewSize.Width);
        LayoutGrid(780);
        var subtitle = "Los mismos controles, en cuatro paneles 2×2: mundo, importación, perfiles/cuenta y personaje.";
        var page = (ScrollViewer)Page("IDs de personaje", subtitle, grid);
        page.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        return page;
    }
}
