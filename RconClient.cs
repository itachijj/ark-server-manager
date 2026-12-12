using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace ArkManager;

public record RconPacket(int Id, int Type, byte[] Body);
public record RconReply(string Text, bool ExplicitBoundary);

/// <summary>Source RCON over TCP. One in-flight request; never retries a command.</summary>
public sealed class RconClient : IDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    TcpClient? tcp;
    string? endpointHost;
    string? endpointPassword;
    int endpointPort;
    int requestId = 100;
    int commandOrdinal;
    readonly HashSet<int> terminators = [];
    public bool Connected { get; private set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(12);
    public TimeSpan QuietWindow { get; set; } = TimeSpan.FromMilliseconds(500);
    // ARK's RCON implementation need not support Source's optional response probe.
    // Default to command-only exchanges; opt in only for servers known to support probes.
    public bool UseResponseProbe { get; set; }
    static readonly UTF8Encoding Utf8 = new(false, false);

    public async Task ConnectAsync(string host, int port, string password, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace) || port is < 1 or > 65535)
            throw new ArgumentException("Host o puerto inválido.");
        if (string.IsNullOrEmpty(password) || password.Contains('\0') || Utf8.GetByteCount(password) > 4096)
            throw new ArgumentException("Introduce una contraseña RCON válida.");
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Dispose();
            endpointHost = host;
            endpointPort = port;
            endpointPassword = password;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(Timeout);
            await OpenAuthenticatedTransportAsync(timeout.Token).ConfigureAwait(false);
            commandOrdinal = 0;
            Connected = true;
        }
        catch { Dispose(); throw; }
        finally { gate.Release(); }
    }

    // A new TCP session is authenticated for every command after a reply without
    // an explicit Source boundary. This prevents late packets from a prior command
    // from being misattributed to the next command. It NEVER resends a command.
    async Task OpenAuthenticatedTransportAsync(CancellationToken token)
    {
        if (endpointHost == null || endpointPassword == null)
            throw new IOException("No hay perfil RCON autenticado.");
        CloseTransport();
        var socket = new TcpClient { NoDelay = true };
        tcp = socket;
        await socket.ConnectAsync(endpointHost, endpointPort, token).ConfigureAwait(false);
        var stream = socket.GetStream();
        int id = ++requestId;
        await WriteAsync(stream, id, 3, endpointPassword, token).ConfigureAwait(false);
        for (int i = 0; i < 8; i++)
        {
            var packet = await ReadAsync(stream, token).ConfigureAwait(false);
            if (packet.Id == -1) throw new UnauthorizedAccessException("Autenticación RCON rechazada.");
            if (packet.Type == 0 && packet.Body.Length == 0) continue;
            if (packet.Id != id) throw new IOException("ID de autenticación RCON incorrecto.");
            if (packet.Type != 2) throw new IOException("Respuesta de autenticación no válida.");
            return;
        }
        throw new IOException("No se recibió confirmación de autenticación.");
    }

    public async Task<RconReply> ExecuteAsync(string command, CancellationToken cancellation = default)
    {
        Commands.ValidateSingle(command);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!Connected) throw new IOException("RCON desconectado.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(Timeout);
            var token = timeout.Token;
            if (tcp == null) await OpenAuthenticatedTransportAsync(token).ConfigureAwait(false);
            if (!Connected || tcp == null) throw new IOException("RCON desconectado.");
            var socket = tcp;
            var stream = socket.GetStream();
            int id = ++requestId, endId = ++requestId;
            int currentOrdinal = ++commandOrdinal;
            // ListPlayers is a small snapshot used by the UI; settle it quickly
            // while retaining the longer window for commands with larger output.
            var responseQuietWindow = command.Equals("ListPlayers", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromMilliseconds(180)
                : QuietWindow;
            await WriteAsync(stream, id, 2, command, token).ConfigureAwait(false);
            if (UseResponseProbe)
            {
                terminators.Add(endId);
                if (terminators.Count > 128) terminators.Remove(terminators.Min());
                await WriteAsync(stream, endId, 0, "", token).ConfigureAwait(false);
            }
            using var result = new MemoryStream();
            bool received = false;
            DateTime quietSince = DateTime.UtcNow;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (received && !stream.DataAvailable)
                {
                    // Some ARK builds ignore Source's probe. Never leave a cancelled partial read.
                    if (DateTime.UtcNow - quietSince >= responseQuietWindow)
                    {
                        var reply = new RconReply(Utf8.GetString(result.ToArray()), false);
                        // No definitive end marker: never reuse this socket for a
                        // later query. Previous delayed packets die with it.
                        CloseTransport();
                        return reply;
                    }
                    if (socket.Client.Poll(0, SelectMode.SelectRead) && socket.Client.Available == 0)
                        throw new IOException("El servidor cerró RCON después del envío; resultado no confirmado.");
                    await Task.Delay(15, token).ConfigureAwait(false);
                    continue;
                }
                var packet = await ReadAsync(stream, token).ConfigureAwait(false);
                if (packet.Id == -1) throw new UnauthorizedAccessException("La sesión RCON ya no está autorizada.");
                if (UseResponseProbe && packet.Id == endId)
                {
                    if (!received) throw new IOException("El servidor no devolvió respuesta al comando.");
                    return new(Utf8.GetString(result.ToArray()), true);
                }
                if (terminators.Contains(packet.Id)) continue; // trailing Source sentinel packet
                if (packet.Id != id || packet.Type != 0)
                    // Do not log packet body or command text: they may contain private data.
                    // This diagnostic identifies protocol incompatibility vs. stale packets.
                    throw new IOException(
                        $"Respuesta RCON fuera de secuencia; consulta n.º {currentOrdinal} desde conexión lógica, " +
                        $"esperado ID={id}/tipo=0, recibido ID={packet.Id}/tipo={packet.Type}, " +
                        $"longitud={packet.Body.Length} bytes. Sesión cerrada; no se reenvió el comando.");
                if (result.Length + packet.Body.Length > 4 * 1024 * 1024) throw new IOException("Respuesta RCON demasiado grande.");
                result.Write(packet.Body); received = true; quietSince = DateTime.UtcNow;
            }
        }
        catch { Dispose(); throw; }
        finally { gate.Release(); }
    }
    void CloseTransport()
    {
        Interlocked.Exchange(ref tcp, null)?.Dispose();
        terminators.Clear();
    }

    public void Dispose()
    {
        Connected = false;
        CloseTransport();
        endpointHost = null;
        endpointPassword = null;
        endpointPort = 0;
    }

    internal static async Task WriteAsync(Stream stream, int id, int type, string body, CancellationToken token)
    {
        var content = Utf8.GetBytes(body);
        var packet = new byte[content.Length + 14];
        BinaryPrimitives.WriteInt32LittleEndian(packet, content.Length + 10);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), id);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), type);
        content.CopyTo(packet, 12);
        try { await stream.WriteAsync(packet, token).ConfigureAwait(false); }
        finally { if (type == 3) { Array.Clear(packet); Array.Clear(content); } }
    }
    internal static async Task<RconPacket> ReadAsync(Stream stream, CancellationToken token)
    {
        var sizeBytes = new byte[4];
        await stream.ReadExactlyAsync(sizeBytes, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(sizeBytes);
        if (length is < 10 or > 1024 * 1024) throw new IOException("Tamaño de paquete RCON inválido.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        if (data[^1] != 0 || data[^2] != 0) throw new IOException("Terminador de paquete RCON inválido.");
        return new(BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)), data[8..^2]);
    }
}
