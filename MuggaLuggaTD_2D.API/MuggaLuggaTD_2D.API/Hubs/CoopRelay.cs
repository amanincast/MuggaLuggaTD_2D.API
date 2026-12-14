using System.Collections.Concurrent;
using System.Net.WebSockets;

namespace MuggaLuggaTD_2D.API.Hubs;

/// <summary>
/// THROWAWAY (next-direction #11), never merged: passes each WebSocket message to the other player in the room, unread.
/// No login, so it is mapped in Development only. A real one needs a ticket from the server, message and room limits.
/// </summary>
public static class CoopRelay
{
    private sealed class Seat(WebSocket socket)
    {
        public readonly WebSocket Socket = socket;
        public readonly SemaphoreSlim Turn = new(1, 1);
    }

    private static readonly ConcurrentDictionary<string, Seat> Seats = new();
    public static long Messages, Bytes;

    public static void MapCoopRelay(this IApplicationBuilder app) => app.Map("/coop-relay", relay => relay.Run(Serve));

    private static async Task Serve(HttpContext http)
    {
        if (http.Request.Path == "/stats")
        {
            var p = System.Diagnostics.Process.GetCurrentProcess();
            await http.Response.WriteAsJsonAsync(new { cpuMs = p.TotalProcessorTime.TotalMilliseconds, workingSet = p.WorkingSet64, gcHeap = GC.GetTotalMemory(false), messages = Messages, bytes = Bytes, seats = Seats.Count });
            return;
        }
        if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
        string room = http.Request.Query["room"].ToString(), role = http.Request.Query["role"].ToString();
        string mine = room + "/" + role, other = room + "/" + (role == "host" ? "guest" : "host");
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var seat = new Seat(socket);
        Seats[mine] = seat;
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var got = await socket.ReceiveAsync(buffer.AsMemory(), http.RequestAborted);
                if (got.MessageType == WebSocketMessageType.Close) break;
                Interlocked.Increment(ref Messages); Interlocked.Add(ref Bytes, got.Count);
                // An echo room answers itself: for measuring the trip to the server alone.
                var to = role == "echo" ? seat : Seats.GetValueOrDefault(other);
                if (to != null) await Send(to, buffer.AsMemory(0, got.Count), got.EndOfMessage);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            Seats.TryRemove(new(mine, seat));
            if (Seats.TryGetValue(other, out var left)) await Send(left, new byte[] { 255 }, true);
        }
    }

    private static async Task Send(Seat to, ReadOnlyMemory<byte> data, bool end)
    {
        await to.Turn.WaitAsync();
        try { if (to.Socket.State == WebSocketState.Open) await to.Socket.SendAsync(data, WebSocketMessageType.Binary, end, CancellationToken.None); }
        catch (WebSocketException) { }
        finally { to.Turn.Release(); }
    }
}
