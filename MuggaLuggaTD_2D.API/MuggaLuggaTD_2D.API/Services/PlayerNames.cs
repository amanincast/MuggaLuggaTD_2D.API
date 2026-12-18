using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The one name a player goes by everywhere (Leaderboards row 6): their display name, or their user name if
/// they have none.
/// </summary>
public static class PlayerNames
{
    public static string Of(string? displayName, string? userName) =>
        !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim()
        : !string.IsNullOrWhiteSpace(userName) ? userName
        : "Unknown";

    /// <summary>The names of these players, by user id. A player with no account row is left out.</summary>
    public static async Task<Dictionary<string, string>> OfAsync(ApplicationDbContext context, IReadOnlyCollection<string> userIds)
    {
        if (userIds.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        var users = await context.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName, u.DisplayName })
            .ToListAsync();
        return users.ToDictionary(u => u.Id, u => Of(u.DisplayName, u.UserName), StringComparer.Ordinal);
    }
}
