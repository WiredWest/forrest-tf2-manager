using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class SourceQueryInfo
{
    public string Name { get; init; } = string.Empty;
    public string Map { get; init; } = string.Empty;
    public int Players { get; init; }
    public int MaxPlayers { get; init; }
    public string Endpoint { get; init; } = string.Empty;
}

public sealed class SourceQueryClient
{
    private readonly SettingsStore _settings;

    private static readonly byte[] InfoRequest =
    [
        0xFF, 0xFF, 0xFF, 0xFF,
        .. Encoding.ASCII.GetBytes("TSource Engine Query\0")
    ];

    private static readonly byte[] PlayerChallengeRequest =
    [
        0xFF, 0xFF, 0xFF, 0xFF,
        0x55,
        0xFF, 0xFF, 0xFF, 0xFF
    ];

    public SourceQueryClient(SettingsStore settings)
    {
        _settings = settings;
    }

    public string LastDiagnostic { get; private set; } =
        "Not queried yet.";

    public string LastPlayerDiagnostic { get; private set; } =
        "Player details have not been queried yet.";

    public async Task<SourceQueryInfo?> QueryAsync(
        int port,
        CancellationToken cancellationToken = default)
    {
        var addresses = GetCandidateAddresses().ToArray();
        var failures = new List<string>();

        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var result = await QueryInfoEndpointAsync(
                    address,
                    port,
                    cancellationToken);

                if (result is not null)
                {
                    LastDiagnostic =
                        $"A2S_INFO responded at {address}:{port}.";

                    return new SourceQueryInfo
                    {
                        Name = result.Name,
                        Map = result.Map,
                        Players = result.Players,
                        MaxPlayers = result.MaxPlayers,
                        Endpoint = $"{address}:{port}"
                    };
                }

                failures.Add($"{address}: no response");
            }
            catch (Exception ex) when (
                ex is SocketException or
                IOException or
                InvalidDataException)
            {
                failures.Add($"{address}: {ex.Message}");
            }
        }

        LastDiagnostic = failures.Count == 0
            ? $"No usable IPv4 address was found for UDP port {port}."
            : $"No A2S_INFO response on UDP {port}. " +
              string.Join("; ", failures);

        return null;
    }

    public async Task<IReadOnlyList<ServerPlayerInfo>> QueryPlayersAsync(
        int port,
        string? preferredEndpoint = null,
        CancellationToken cancellationToken = default)
    {
        var addresses = GetPlayerCandidateAddresses(preferredEndpoint).ToArray();
        var failures = new List<string>();

        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var players = await QueryPlayerEndpointAsync(
                    address,
                    port,
                    cancellationToken);

                if (players is not null)
                {
                    LastPlayerDiagnostic =
                        $"A2S_PLAYER responded at {address}:{port} with {players.Count} player record(s).";
                    return players;
                }

                failures.Add($"{address}: no response");
            }
            catch (Exception ex) when (
                ex is SocketException or
                IOException or
                InvalidDataException)
            {
                failures.Add($"{address}: {ex.Message}");
            }
        }

        LastPlayerDiagnostic = failures.Count == 0
            ? $"No usable IPv4 address was found for A2S_PLAYER on UDP {port}."
            : $"No A2S_PLAYER response on UDP {port}. " +
              string.Join("; ", failures);

        return [];
    }

    private IEnumerable<IPAddress> GetPlayerCandidateAddresses(
        string? preferredEndpoint)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preferredAddress = preferredEndpoint?.Split(':', 2)[0].Trim();

        if (IPAddress.TryParse(preferredAddress, out var parsed) &&
            parsed.AddressFamily == AddressFamily.InterNetwork &&
            seen.Add(parsed.ToString()))
        {
            yield return parsed;
        }

        foreach (var address in GetCandidateAddresses())
        {
            if (seen.Add(address.ToString()))
                yield return address;
        }
    }

    private IEnumerable<IPAddress> GetCandidateAddresses()
    {
        var seen = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        if (IPAddress.TryParse(
                _settings.Current.BindAddress,
                out var configured) &&
            configured.AddressFamily == AddressFamily.InterNetwork &&
            seen.Add(configured.ToString()))
        {
            yield return configured;
        }

        if (seen.Add(IPAddress.Loopback.ToString()))
            yield return IPAddress.Loopback;

        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up ||
                network.NetworkInterfaceType is
                    NetworkInterfaceType.Loopback or
                    NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = network.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily ==
                        AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(unicast.Address) &&
                    seen.Add(unicast.Address.ToString()))
                {
                    yield return unicast.Address;
                }
            }
        }
    }

    private static async Task<SourceQueryInfo?> QueryInfoEndpointAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(address, port);
        await udp.SendAsync(InfoRequest, cancellationToken);

        var response = await ReceiveWithTimeoutAsync(
            udp,
            cancellationToken);

        if (response is null || response.Length < 6)
            return null;

        if (response[4] == 0x41 && response.Length >= 9)
        {
            var challenged = new byte[InfoRequest.Length + 4];
            Buffer.BlockCopy(
                InfoRequest,
                0,
                challenged,
                0,
                InfoRequest.Length);
            Buffer.BlockCopy(
                response,
                5,
                challenged,
                InfoRequest.Length,
                4);

            await udp.SendAsync(challenged, cancellationToken);
            response = await ReceiveWithTimeoutAsync(
                udp,
                cancellationToken);

            if (response is null || response.Length < 6)
                return null;
        }

        return ParseInfo(response);
    }

    private static async Task<IReadOnlyList<ServerPlayerInfo>?> QueryPlayerEndpointAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(address, port);
        await udp.SendAsync(PlayerChallengeRequest, cancellationToken);

        var response = await ReceiveWithTimeoutAsync(
            udp,
            cancellationToken);

        if (response is null || response.Length < 9)
            return null;

        if (response[4] != 0x41)
            return response[4] == 0x44 ? ParsePlayers(response) : null;

        var request = new byte[9];
        request[0] = 0xFF;
        request[1] = 0xFF;
        request[2] = 0xFF;
        request[3] = 0xFF;
        request[4] = 0x55;
        Buffer.BlockCopy(response, 5, request, 5, 4);

        await udp.SendAsync(request, cancellationToken);
        response = await ReceiveWithTimeoutAsync(
            udp,
            cancellationToken);

        return response is null ? null : ParsePlayers(response);
    }

    private static async Task<byte[]?> ReceiveWithTimeoutAsync(
        UdpClient udp,
        CancellationToken cancellationToken)
    {
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeout.CancelAfter(TimeSpan.FromMilliseconds(1100));

        try
        {
            var result = await udp.ReceiveAsync(timeout.Token);
            return result.Buffer;
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static SourceQueryInfo? ParseInfo(byte[] data)
    {
        if (data.Length < 6 ||
            data[0] != 0xFF ||
            data[1] != 0xFF ||
            data[2] != 0xFF ||
            data[3] != 0xFF ||
            data[4] != 0x49)
        {
            return null;
        }

        var index = 5;
        index++;

        var name = ReadCString(data, ref index);
        var map = ReadCString(data, ref index);
        _ = ReadCString(data, ref index);
        _ = ReadCString(data, ref index);

        if (index + 4 > data.Length)
            return null;

        index += 2;
        var players = data[index++];
        var maxPlayers = data[index++];

        return new SourceQueryInfo
        {
            Name = name,
            Map = map,
            Players = players,
            MaxPlayers = maxPlayers
        };
    }

    private static IReadOnlyList<ServerPlayerInfo>? ParsePlayers(byte[] data)
    {
        if (data.Length < 6 ||
            data[0] != 0xFF ||
            data[1] != 0xFF ||
            data[2] != 0xFF ||
            data[3] != 0xFF ||
            data[4] != 0x44)
        {
            return null;
        }

        var count = data[5];
        var index = 6;
        var players = new List<ServerPlayerInfo>(count);

        for (var playerIndex = 0; playerIndex < count; playerIndex++)
        {
            if (index >= data.Length)
                break;

            index++;
            var name = ReadCString(data, ref index);
            if (index + 8 > data.Length)
                break;

            var score = BitConverter.ToInt32(data, index);
            index += 4;
            var duration = BitConverter.ToSingle(data, index);
            index += 4;

            players.Add(new ServerPlayerInfo
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Unnamed player" : name,
                Score = score,
                ConnectedSeconds = Math.Max(0, duration)
            });
        }

        return players;
    }

    private static string ReadCString(
        byte[] data,
        ref int index)
    {
        var start = index;
        while (index < data.Length && data[index] != 0)
            index++;

        var value = Encoding.UTF8.GetString(
            data,
            start,
            Math.Max(0, index - start));

        if (index < data.Length)
            index++;

        return value;
    }
}
