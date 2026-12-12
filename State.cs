using System.Text.Json;

namespace ArkManager;

public record ServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Nuevo servidor";
    public string Edition { get; set; } = "ASE";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 27020;
    public string ChatName { get; set; } = "";
    public bool RememberPassword { get; set; }
    public string WorldName { get; set; } = "";
    public List<string> KnownWorlds { get; set; } = [];
    public override string ToString() => $"{Edition} · {Name}";
}

public sealed class CharacterIdentityRecord
{
    public string AccountId { get; set; } = "";
    public string CharacterName { get; set; } = "";
    public uint PlayerDataId { get; set; }
    public uint? ArchivePlayerDataId { get; set; }
    public string ArchiveCharacterName { get; set; } = "";
    public uint? ManualPlayerDataId { get; set; }
    public string ManualCharacterName { get; set; } = "";
    public string Source { get; set; } = "archive";
    public bool IdentityConfirmed { get; set; }
    public DateTimeOffset? IdentityConfirmedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ImportedAt { get; set; }
    public DateTimeOffset? ProfileModifiedAt { get; set; }
    public string ArchiveName { get; set; } = "";
    public CharacterIdentityRecord Copy() => (CharacterIdentityRecord)MemberwiseClone();
}

public class Settings
{
    public string Theme { get; set; } = "epic";
    public string Accent { get; set; } = "#00ded8";
    public string SelectedId { get; set; } = "ase";
    public bool Timestamps { get; set; } = true;
    public Dictionary<string, ChatTranscript> ChatTranscripts { get; set; } = new(StringComparer.Ordinal);
    public List<SavedQuickCommand> SavedQuickCommands { get; set; } = [];
    public Dictionary<string, List<ActionHistoryEntry>> ActionHistory { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, ExternalAccountProfile>> ExternalProfiles { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, CharacterIdentityRecord>> CharacterIdentities { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ServerToolsData> ServerTools { get; set; } = new(StringComparer.Ordinal);
    public List<ServerProfile> Profiles { get; set; } = [
        new() { Id = "ase", Name = "ARK ASE — Sin configurar", Edition = "ASE" },
        new() { Id = "asa", Name = "ARK ASA — Sin configurar", Edition = "ASA" }
    ];
    public ServerProfile? Selected => Profiles.FirstOrDefault(p => p.Id == SelectedId);
    public static bool ValidColor(string color) => System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$");
    public static string? Validate(ServerProfile p) => string.IsNullOrWhiteSpace(p.Name) ? "Escribe un nombre de perfil." :
        p.Port is < 1 or > 65535 ? "El puerto debe estar entre 1 y 65535." :
        p.Edition is not ("ASE" or "ASA") ? "Selecciona ASE o ASA." :
        !string.IsNullOrWhiteSpace(p.ChatName) && (p.ChatName.Length > 32 || !System.Text.RegularExpressions.Regex.IsMatch(p.ChatName, @"^[\p{L}\p{N} _.-]+$"))
            ? "El nombre de chat admite hasta 32 letras, números, espacios, puntos, guiones y guion bajo." : null;
}

public sealed class ChatTranscript
{
    public List<string> Lines { get; set; } = [];
    public List<string> LastServerSnapshot { get; set; } = [];
}

public sealed class SavedQuickCommand
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
}

public sealed class ActionHistoryEntry
{
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string Target { get; set; } = "";
    public string Command { get; set; } = "";
    public string Result { get; set; } = "";
}

public sealed class ExternalAccountProfile
{
    public string DisplayName { get; set; } = "";
    public string ProfileUrl { get; set; } = "";
}

public class StateStore(string path)
{
    public string Path { get; } = path;
    public string? Warning { get; private set; }
    public Settings Load()
    {
        if (!File.Exists(Path)) return new();
        try
        {
            var state = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path)) ?? throw new JsonException();
            if (state.Theme is not ("epic" or "minimal" or "light") || !Settings.ValidColor(state.Accent)
                || state.Profiles is null || state.Profiles.Any(p => p is null || Settings.Validate(p) != null)
                || state.CharacterIdentities is null
                || state.ChatTranscripts is null || state.ChatTranscripts.Any(pair => string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Value is null || pair.Value.Lines is null || pair.Value.LastServerSnapshot is null)
                || state.SavedQuickCommands is null || state.SavedQuickCommands.Any(command => command is null
                    || string.IsNullOrWhiteSpace(command.Name) || string.IsNullOrWhiteSpace(command.Command))
                || state.ActionHistory is null || state.ActionHistory.Any(pair => string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Value is null || pair.Value.Any(entry => entry is null))
                || state.ExternalProfiles is null || state.ExternalProfiles.Any(pair => string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Value is null || pair.Value.Any(profile => !System.Text.RegularExpressions.Regex.IsMatch(profile.Key, "^[A-Za-z0-9]{1,64}$")
                        || profile.Value is null || profile.Value.DisplayName is null || profile.Value.DisplayName.Length > 80
                        || profile.Value.ProfileUrl is null || profile.Value.ProfileUrl.Length > 2048
                        || (profile.Value.ProfileUrl.Length > 0 && (!Uri.TryCreate(profile.Value.ProfileUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))))
                || state.ServerTools is null || state.ServerTools.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null
                    || pair.Value.Notices is null || pair.Value.Notices.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id)
                        || item.Message is null || item.Message.Length is 0 or > 240 || item.NextRunAt == default
                        || item.Repeat is not ("once" or "daily" or "weekly") || item.Status is null || item.Status.Length > 300)
                    || pair.Value.JoinWelcome is null || pair.Value.JoinWelcome.Message is null || pair.Value.JoinWelcome.Message.Length is 0 or > 240
                        || pair.Value.JoinWelcome.Destination is not ("private" or "global")
                    || pair.Value.Notes is null || pair.Value.Notes.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id)
                        || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 80 || string.IsNullOrWhiteSpace(item.Body) || item.Body.Length > 2000))
                || state.CharacterIdentities.Values.Any(accounts => accounts is null || accounts.Any(pair =>
                    pair.Value is null || pair.Key != pair.Value.AccountId || !System.Text.RegularExpressions.Regex.IsMatch(pair.Key, "^[A-Za-z0-9]{1,64}$") || pair.Value.PlayerDataId == 0))
                || state.Profiles.Select(p => p.Id).Distinct().Count() != state.Profiles.Count)
                throw new JsonException();
            if (state.Selected is null) state.SelectedId = state.Profiles.FirstOrDefault()?.Id ?? "";
            return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            Warning = "No se pudo leer la configuración. Se usan valores iniciales; el archivo no se ha modificado.";
            return new();
        }
    }
    public void Save(Settings state)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, Path, true);
    }
}

public sealed class ServerToolsData
{
    public List<ScheduledServerNotice> Notices { get; set; } = [];
    public JoinWelcomeSettings JoinWelcome { get; set; } = new();
    public List<ServerNote> Notes { get; set; } = [];
}

public sealed class JoinWelcomeSettings
{
    public bool Enabled { get; set; }
    public string Message { get; set; } = "¡Bienvenido, {nombre}!";
    public string Destination { get; set; } = "private";
}

public sealed class ScheduledServerNotice
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Message { get; set; } = "";
    public DateTimeOffset NextRunAt { get; set; }
    public string Repeat { get; set; } = "once";
    public bool Active { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public string Status { get; set; } = "Pausado";
}

public sealed class ServerNote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

static class StateTests
{
    public static int Run()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ArkManagerTest-" + Guid.NewGuid());
        try
        {
            var store = new StateStore(System.IO.Path.Combine(folder, "settings.json"));
            var s = store.Load();
            Assert(s.Selected?.Edition == "ASE", "default ASE");
            foreach (var theme in new[] { "epic", "minimal", "light" })
            {
                s.Theme = theme; s.Accent = "#8050df"; s.SelectedId = "asa";
                store.Save(s); var loaded = new StateStore(store.Path).Load();
                Assert(loaded.Theme == theme && loaded.Accent == s.Accent && loaded.Selected?.Edition == "ASA", "settings roundtrip");
            }
            var profile = new ServerProfile { Name = "Prueba local", ChatName = "Survivor", Host = "", Edition = "ASE", Port = 27021 };
            s.Profiles.Add(profile); s.SelectedId = profile.Id; store.Save(s);
            Assert(store.Load().Selected?.Port == 27021 && store.Load().Selected?.ChatName == "Survivor", "profile creation and chat name persistence");
            s.Profiles.Remove(profile); s.SelectedId = "ase"; store.Save(s);
            Assert(store.Load().Profiles.Count == 2, "profile deletion");
            Assert(Settings.Validate(new() { Port = 0 }) != null, "invalid port");
            File.WriteAllText(store.Path, "bad json");
            Assert(store.Load().Profiles.Count == 2 && store.Warning != null, "corrupt settings recovery");
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "self-test-result.txt"), "PASS: themes, accent, ASE/ASA, profiles, selection persistence, validation, corrupt settings recovery.");
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "self-test-result.txt"), ex.ToString()); return 1;
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
    static void Assert(bool value, string name) { if (!value) throw new Exception(name); }
}
