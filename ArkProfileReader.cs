using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives.Rar;

namespace ArkManager;

public sealed record ImportedCharacterProfile(string AccountId, string CharacterName, uint PlayerDataId, DateTimeOffset? ModifiedAt, string WorldName);
public sealed record ProfileImportResult(IReadOnlyList<ImportedCharacterProfile> Profiles, int Skipped, string ArchiveName, IReadOnlyList<string> DetectedWorlds);

public static class ArkProfileReader
{
    const int MaxProfileBytes = 2 * 1024 * 1024;
    const int MaxProfiles = 500;
    static readonly byte[] IdProperty = Encoding.ASCII.GetBytes("PlayerDataID\0");
    static readonly byte[] NameProperty = Encoding.ASCII.GetBytes("PlayerCharacterName\0");

    public static ProfileImportResult ReadRar(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("No se encontró el archivo RAR.");
        var found = new List<ImportedCharacterProfile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var worlds = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;
        using var archive = RarArchive.OpenArchive(path);
        var entries = archive.Entries.ToArray();
        foreach (var entry in entries)
        {
            var key = entry.Key ?? "";
            if (!entry.IsDirectory && key.EndsWith(".ark", StringComparison.OrdinalIgnoreCase))
            {
                var world = WorldFromSavePath(key);
                if (!string.IsNullOrWhiteSpace(world)) worlds.Add(world);
            }
        }
        foreach (var entry in entries)
        {
            var key = entry.Key ?? "";
            if (entry.IsDirectory || !key.EndsWith(".arkprofile", StringComparison.OrdinalIgnoreCase)) continue;
            var pathParts = key.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (found.Count + skipped >= MaxProfiles) throw new InvalidDataException("El archivo contiene demasiados perfiles (límite 500).");
            var leaf = key.Replace('\\', '/').Split('/').LastOrDefault() ?? "";
            var accountId = Path.GetFileNameWithoutExtension(leaf);
            var matchingWorlds = pathParts.Take(pathParts.Length - 1).Where(part => worlds.Contains(part)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var profileWorld = matchingWorlds.Length == 1 ? matchingWorlds[0] : worlds.Count == 1 ? worlds.First() : "";
            var identityKey = profileWorld + "::" + accountId;
            if (!Regex.IsMatch(accountId, "^[A-Za-z0-9]{1,64}$") || entry.Size <= 0 || entry.Size > MaxProfileBytes || !seen.Add(identityKey))
            { skipped++; continue; }
            try
            {
                using var source = entry.OpenEntryStream();
                using var output = new MemoryStream((int)entry.Size);
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxProfileBytes) throw new InvalidDataException("El perfil supera el límite de lectura.");
                    output.Write(buffer, 0, read);
                }
                var bytes = output.ToArray();
                var id = ReadUInt64Property(bytes, IdProperty);
                if (id is 0 or > uint.MaxValue) throw new InvalidDataException("PlayerDataID está fuera del rango compatible con ASE.");
                var name = ReadStringProperty(bytes, NameProperty) ?? "";
                found.Add(new(accountId, name, (uint)id, entry.LastModifiedTime, profileWorld));
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException)
            { skipped++; }
        }
        if (found.Count == 0) throw new InvalidDataException("No se encontró ningún perfil .arkprofile legible con PlayerDataID.");
        return new(found, skipped, Path.GetFileName(path), worlds.ToArray());
    }

    static string WorldFromSavePath(string key)
    {
        var leaf = key.Replace('\\', '/').Split('/').LastOrDefault() ?? "";
        var stem = Path.GetFileNameWithoutExtension(leaf);
        stem = Regex.Replace(stem, @"_\d{2}\.\d{2}\.\d{4}_\d{2}\.\d{2}\.\d{2}$", "", RegexOptions.IgnoreCase);
        stem = Regex.Replace(stem, @"_(AntiCorruptionBackup|NewLaunchBackup)$", "", RegexOptions.IgnoreCase);
        return IsWorldFolder(stem) ? stem : "";
    }

    static bool IsWorldFolder(string value) => value.Length is > 0 and <= 64
        && !Regex.IsMatch(value, @"^(Saved|SavedArks|SavedArksLocal|ShooterGame|WindowsServer)$", RegexOptions.IgnoreCase)
        && Regex.IsMatch(value, @"^[\p{L}\p{N}_. -]+$");

    static ulong ReadUInt64Property(byte[] data, byte[] name)
    {
        var offset = Find(data, name);
        if (offset < 0) throw new InvalidDataException("Falta PlayerDataID.");
        offset += name.Length;
        var type = ReadFString(data, ref offset, 64);
        if (type != "UInt64Property") throw new InvalidDataException("PlayerDataID tiene un tipo inesperado.");
        int size = ReadInt32(data, ref offset);
        _ = ReadInt32(data, ref offset); // Array index
        if (size != 8 || offset + size > data.Length) throw new InvalidDataException("PlayerDataID no contiene exactamente 8 bytes.");
        return BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset, 8));
    }

    static string? ReadStringProperty(byte[] data, byte[] name)
    {
        var offset = Find(data, name);
        if (offset < 0) return null;
        offset += name.Length;
        var type = ReadFString(data, ref offset, 64);
        if (type != "StrProperty") throw new InvalidDataException("PlayerCharacterName tiene un tipo inesperado.");
        int size = ReadInt32(data, ref offset);
        _ = ReadInt32(data, ref offset); // Array index
        if (size < 4 || size > 4096 || offset + size > data.Length) throw new InvalidDataException("PlayerCharacterName tiene una longitud inválida.");
        int chars = ReadInt32(data, ref offset);
        int bytes = Math.Abs(chars) * (chars < 0 ? 2 : 1);
        if (chars == int.MinValue || bytes > size - 4 || offset + bytes > data.Length) throw new InvalidDataException("PlayerCharacterName está truncado.");
        var result = chars < 0 ? Encoding.Unicode.GetString(data, offset, bytes) : Encoding.UTF8.GetString(data, offset, bytes);
        return result.TrimEnd('\0').Trim();
    }

    static string ReadFString(byte[] data, ref int offset, int maxChars)
    {
        int length = ReadInt32(data, ref offset);
        if (length < 1 || length > maxChars || offset + length > data.Length || data[offset + length - 1] != 0)
            throw new InvalidDataException("Nombre de propiedad inválido.");
        var result = Encoding.ASCII.GetString(data, offset, length - 1);
        offset += length;
        return result;
    }

    static int ReadInt32(byte[] data, ref int offset)
    {
        if (offset < 0 || offset + 4 > data.Length) throw new EndOfStreamException();
        var result = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
        offset += 4;
        return result;
    }

    static int Find(byte[] haystack, byte[] needle)
    {
        var span = haystack.AsSpan();
        var index = span.IndexOf(needle);
        if (index < 0) return -1;
        if (span[(index + needle.Length)..].IndexOf(needle) >= 0) throw new InvalidDataException("La propiedad aparece duplicada; se omitió por seguridad.");
        return index;
    }
}
