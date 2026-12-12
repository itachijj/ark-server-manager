using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace ArkManager;

public record OnlinePlayer(string Name, string AccountId)
{
    // Account IDs (Steam/EOS) and list row indexes are NEVER treated as character IDs.
    public uint? CharacterId { get; set; }
    public bool CharacterIdVerified { get; set; }
    public string CharacterName { get; set; } = "";
    public string IdentitySource { get; set; } = "";
    public override string ToString() => $"{Name}  |  {AccountId}  |  personaje: {(CharacterIdVerified ? CharacterId?.ToString() : CharacterId is null ? "sin ID" : $"{CharacterId} · guardado")}";
}
public static class PlayerParser
{
    public static List<OnlinePlayer> Parse(string response)
    {
        if (Regex.IsMatch(response.Trim(), @"^(No Players Connected[.!]?|No players connected|No Players|Players \(0\):|0 players)$", RegexOptions.IgnoreCase)) return [];
        var players = new List<OnlinePlayer>();
        foreach (var line in response.Replace("\r", "").Split('\n').Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var match = Regex.Match(line, @"^\s*\d+[.)]\s*(?<name>.+),\s*(?<account>[A-Za-z0-9]{1,64})\s*$");
            if (!match.Success) throw new FormatException("Formato ListPlayers no reconocido. Consulta la salida de consola; no se ha inventado ninguna identidad.");
            var account = match.Groups["account"].Value;
            if (players.Any(p => p.AccountId == account)) throw new FormatException("ListPlayers contiene IDs duplicados.");
            players.Add(new(match.Groups["name"].Value.Trim(), account));
        }
        if (string.IsNullOrWhiteSpace(response)) throw new FormatException("ListPlayers devolvió una respuesta vacía; lista desconocida.");
        return players;
    }
}
public record CatalogItem
{
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string Code { get; init; } = "";
    public string Blueprint { get; init; } = "";
    public int? NumericId { get; init; }
    public string[] Editions { get; init; } = [];
    public bool SupportsQuality { get; init; }
    public bool SupportsBlueprint { get; init; }
    public string Source { get; init; } = "";
    public string Notes { get; init; } = "";
    public string Aliases { get; init; } = "";
    public override string ToString() => $"{Name}  ·  {Category}";
}
public class ItemCatalog
{
    public string Version { get; set; } = "";
    public string Attribution { get; set; } = "";
    public List<CatalogItem> Items { get; set; } = [];
    public static ItemCatalog Load()
    {
        // Optional explicit local override permits versioned, audited expansion without networking.
        var path = Path.Combine(AppContext.BaseDirectory, "catalog.json");
        using var stream = File.Exists(path) ? File.OpenRead(path) : typeof(ItemCatalog).Assembly.GetManifestResourceStream("ArkManager.catalog.json")!;
        var result = JsonSerializer.Deserialize<ItemCatalog>(stream) ?? throw new FormatException("Catálogo vacío.");
        foreach (var item in result.Items)
            if (!Commands.ValidBlueprint(item.Blueprint) || item.Editions.Any(e => e is not ("ASE" or "ASA")))
                throw new FormatException("Ruta o edición inválida en catálogo local.");
        return result;
    }
    public IEnumerable<CatalogItem> Search(string edition, string query) => Items.Where(i => i.Editions.Contains(edition) &&
        (i.Name + " " + i.Code + " " + i.Blueprint + " " + i.Category + " " + i.Aliases + " " + i.NumericId).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
}
public static class Commands
{
    public static void ValidateSingle(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || Encoding.UTF8.GetByteCount(command) > 4096 || command.Any(char.IsControl) || command.IndexOfAny(['|', ';']) >= 0)
            throw new ArgumentException("Usa un solo comando, sin saltos de línea, separadores | o ; ni caracteres de control (máx. 4096 bytes).");
        if (Regex.IsMatch(command, @"\b(enablecheats|serveradminpassword|rconpassword)\b", RegexOptions.IgnoreCase))
            throw new ArgumentException("No escribas contraseñas en la consola. Usa el campo protegido del perfil.");
    }
    public static bool ValidBlueprint(string path) => Regex.IsMatch(path, @"^Blueprint'/Game/[A-Za-z0-9_/.]+\.[A-Za-z0-9_]+\'$", RegexOptions.CultureInvariant);
    public static string Give(OnlinePlayer player, CatalogItem item, string edition, int quantity, decimal quality, bool blueprint, bool numeric = false)
    {
        if (!player.CharacterIdVerified || player.CharacterId is null or 0) throw new ArgumentException("Verifica el ID interno del personaje; no uses SteamID/EOS ni el número de fila.");
        if (!item.Editions.Contains(edition)) throw new ArgumentException("Ítem no catalogado para esta edición.");
        if (quantity is < 1 or > 10000) throw new ArgumentException("Cantidad permitida por esta app: 1–10000.");
        if (quality < 0 || quality > 100 || (!item.SupportsQuality && quality != 0)) throw new ArgumentException("Calidad inválida. Usa 0 en ítems sin calidad; límite de la app: 100.");
        if (blueprint && !item.SupportsBlueprint) throw new ArgumentException("Este ítem no admite plano en el catálogo.");
        if (!ValidBlueprint(item.Blueprint)) throw new ArgumentException("Blueprint path inválido.");
        string command;
        var tail = $"{quantity} {quality.ToString(CultureInfo.InvariantCulture)} {(blueprint ? 1 : 0)}";
        if (numeric)
        {
            if (edition != "ASE" || item.NumericId is null or < 1) throw new ArgumentException("El ID numérico solo se ofrece para ASE cuando está documentado; usa Blueprint path para ASA.");
            command = $"GiveItemNumToPlayer {player.CharacterId} {item.NumericId} {tail}";
        }
        else command = $"GiveItemToPlayer {player.CharacterId} \"{item.Blueprint}\" {tail}";
        ValidateSingle(command); return command;
    }
    public static string AccountAction(string action, OnlinePlayer player)
    {
        if (action is not ("KickPlayer" or "BanPlayer")) throw new ArgumentException("Acción inválida.");
        if (!Regex.IsMatch(player.AccountId, "^[A-Za-z0-9]{1,64}$")) throw new ArgumentException("ID de cuenta inválido.");
        return action + " " + player.AccountId;
    }
}
