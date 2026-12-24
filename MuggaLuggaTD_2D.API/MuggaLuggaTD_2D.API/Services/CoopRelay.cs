using System.Net.WebSockets;
using System.Security.Claims;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Carries a co-op fight between its players (design co-op §4, party §6, Unity repo), unread but for the second byte, a seat. The host
/// writes who a message is for, one seat or <see cref="Everyone"/>; a guest's goes to the host only. Each arrives with the sender's seat there, the server's word. Its own WebSocket rather than the hub, for small binary messages 50 times a second. A player gets in with their
/// login and the single-use ticket of their own fight (<c>GET coop/rooms/{id}/run</c>). A connection that goes, or is
/// silent too long, ends co-op for that player at once (<see cref="CoopService.DroppedAsync"/>).
/// </summary>
public static class CoopRelay
{
    public const string Path = "/coop-relay", TicketHeader = "X-Coop-Ticket";

    /// <summary>First bytes from here up are the server's own; one sent by a player is dropped.</summary>
    public const byte ServerBytes = 0xF0;
    public const byte Lost = 0xFD, Won = 0xFE, PartnerGone = 0xFF;

    /// <summary>The second byte of a host's message that is for every guest.</summary>
    public const byte Everyone = 0xFF;

    private const int MostBytes = 32 * 1024;
    private const double MessagesPerSecond = 240, BytesPerSecond = 128 * 1024, BurstSeconds = 2;
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);

    public static void MapCoopRelay(this IEndpointRouteBuilder app) => app.MapGet(Path, RunAsync).RequireAuthorization();

    private static async Task RunAsync(HttpContext http, CoopRooms rooms, IServiceScopeFactory scopes, TimeProvider clock,
        IHostApplicationLifetime server, ILogger<CoopService> logger)
    {
        if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        string userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        if (rooms.TakeTicket(userId, http.Request.Headers[TicketHeader], clock.GetUtcNow().UtcDateTime) is not { } way)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var (room, seat, fight, line) = way;
        try
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            using var over = CancellationTokenSource.CreateLinkedTokenSource(line.Cut, http.RequestAborted);
            var sending = SendAsync(socket, line, over);
            await ReceiveAsync(socket, room, seat, fight, over.Token);
            line.Finish();
            await sending;
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        catch (Exception e) { logger.LogWarning(e, "A co-op connection failed."); }
        finally
        {
            lock (seat) if (seat.Line == line) seat.Line = null;
            // A server going down cuts every line itself: nobody dropped. The next one settles the fight, and everyone is paid back.
            if (!server.ApplicationStopping.IsCancellationRequested) try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<CoopService>().DroppedAsync(room, seat, fight);
            }
            catch (Exception e) { logger.LogError(e, "A dropped co-op player was not settled; the sweep tries again."); }
        }
    }

    /// <summary>Passes on what the player sends until they close, go silent or break the rules. Too fast is slowed, not cut: every event matters.</summary>
    private static async Task ReceiveAsync(WebSocket socket, CoopRoom room, CoopSeat seat, Guid fight, CancellationToken over)
    {
        var buffer = new byte[MostBytes];
        double messages = MessagesPerSecond * BurstSeconds, bytes = BytesPerSecond * BurstSeconds;
        long last = Environment.TickCount64;
        while (socket.State == WebSocketState.Open)
        {
            int length = 0;
            using (var silent = CancellationTokenSource.CreateLinkedTokenSource(over))
            {
                silent.CancelAfter(Silence);   // for the whole message, so one sent a byte at a time is silence too
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(length), silent.Token);
                    if (part.MessageType != WebSocketMessageType.Binary) return;
                    length += part.Count;
                    if (part.EndOfMessage) break;
                    if (length == buffer.Length) return;
                }
            }

            long now = Environment.TickCount64;
            double since = (now - last) / 1000.0;
            last = now;
            messages = Math.Min(MessagesPerSecond * BurstSeconds, messages + since * MessagesPerSecond) - 1;
            bytes = Math.Min(BytesPerSecond * BurstSeconds, bytes + since * BytesPerSecond) - length;
            double wait = Math.Max(-messages / MessagesPerSecond, -bytes / BytesPerSecond);
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), over);

            if (length == 0 || buffer[0] >= ServerBytes || room.FightId != fight) continue;
            if (length < 2) continue;   // only a sign of life
            byte to = buffer[1];
            buffer[1] = room.NumberOf(seat);
            var message = buffer.AsSpan(0, length).ToArray();
            if (seat != room.Host) room.Host.Line?.Send(message);
            else foreach (var guest in room.Guests) if (to == Everyone || to == room.NumberOf(guest)) guest.Line?.Send(message);
        }
    }

    /// <summary>Sends what waits until the line is finished, then closes, giving the player a moment to close too.</summary>
    private static async Task SendAsync(WebSocket socket, CoopLine line, CancellationTokenSource over)
    {
        try
        {
            await foreach (var message in line.ReadAsync())
                await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Binary, true, over.Token);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, over.Token);
            over.CancelAfter(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { line.CutNow(); }
    }
}
