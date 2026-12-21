using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The letters a friendship writes (co-op): <see cref="LetterKind.FriendAsked"/> to whoever is asked and
/// <see cref="LetterKind.FriendAccepted"/> to whoever asked, in every live realm the two both play in. Friendship is
/// account-wide; letters are per realm, so each shared realm gets its own. Never throws (<see cref="LetterService.SendAsync"/>).
/// </summary>
public class FriendLetters
{
    private readonly ApplicationDbContext _context;
    private readonly LetterService _letters;
    private readonly TimeProvider _clock;

    public FriendLetters(ApplicationDbContext context, LetterService letters, TimeProvider clock)
    {
        _context = context;
        _letters = letters;
        _clock = clock;
    }

    /// <summary>
    /// <paramref name="requesterId"/> asked <paramref name="addresseeId"/>. At most one letter a day per pair, however often
    /// a request is taken back and made again: the key is the pair and the day, not the request.
    /// </summary>
    public Task AskedAsync(string requesterId, string addresseeId)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return SendAsync(addresseeId, requesterId, LetterKind.FriendAsked, $"friend-asked:{requesterId}:{now:yyyyMMdd}", now);
    }

    /// <summary><paramref name="addresseeId"/> accepted <paramref name="requesterId"/>'s request <paramref name="friendshipId"/>.</summary>
    public Task AcceptedAsync(Guid friendshipId, string requesterId, string addresseeId) =>
        SendAsync(requesterId, addresseeId, LetterKind.FriendAccepted, $"friend-accepted:{friendshipId}", _clock.GetUtcNow().UtcDateTime);

    private async Task SendAsync(string to, string from, LetterKind kind, string dedupKey, DateTime now)
    {
        var realms = await SharedRealmsAsync(to, from);
        if (realms.Count == 0) return;
        var name = await _context.Users.AsNoTracking().Where(u => u.Id == from)
            .Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync() ?? "Someone";
        foreach (var realm in realms)
            await _letters.SendAsync(realm, to, kind, now, dedupKey, subjectId: from, actorName: name);
    }

    /// <summary>Live realms (not deleted) where both players have a save.</summary>
    internal async Task<List<Guid>> SharedRealmsAsync(string a, string b) =>
        await _context.PlayerGameData.AsNoTracking()
            .Where(p => p.UserId == a && p.GameInstance.DeletedAt == null)
            .Select(p => p.GameInstanceId)
            .Where(realm => _context.PlayerGameData.Any(o => o.GameInstanceId == realm && o.UserId == b))
            .Distinct()
            .ToListAsync();
}
