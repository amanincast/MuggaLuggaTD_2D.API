using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <param name="Lifts">Whether the fall of a core world's last lord lifts its realm's level cap ("LevelCap:Lifts" in the
/// configuration). Off until the Underworld is released: until then every realm's cap is 30.</param>
public sealed record LevelCapSettings(bool Lifts = false)
{
    public static LevelCapSettings From(IConfiguration configuration) => new(configuration.GetValue("LevelCap:Lifts", false));
}

/// <summary>How often a realm's cap was lifted this season, and when.</summary>
public sealed record RealmLifts(int Lifts, DateTime? First, DateTime? Second, DateTime? Third)
{
    public long Cap => CharacterProgression.CapFor(Lifts);

    /// <summary>When each came, oldest first.</summary>
    public IEnumerable<DateTime?> Times => new[] { First, Second, Third }.Take(Lifts);

    /// <summary>The cap that held at <paramref name="at"/>, for a fight settled or collected later than it was fought.</summary>
    public long CapAt(DateTime at) => CharacterProgression.CapFor(Times.Count(lifted => lifted == null || lifted <= at));
}

/// <summary>
/// A realm's level cap this season (worlds-story §5, Unity repo): 30, and 5 more for each core world whose last lord has
/// fallen in it. The one place it is lifted, and asked for.
/// </summary>
public static class RealmLevels
{
    /// <summary>Which lift each world's last lord gives.</summary>
    public const int Sovereign = 1, LordOfDeath = 2, JudgingLight = 3;

    /// <summary>The realm's cap now. A realm that isn't there has the first.</summary>
    public static async Task<long> CapAsync(ApplicationDbContext context, Guid gameInstanceId) => (await LiftsAsync(context, gameInstanceId)).Cap;

    /// <summary>The realm's lifts now, read afresh.</summary>
    public static async Task<RealmLifts> LiftsAsync(ApplicationDbContext context, Guid gameInstanceId) =>
        await context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId)
            .Select(g => new RealmLifts(g.LevelLifts, g.LevelLift1At, g.LevelLift2At, g.LevelLift3At)).FirstOrDefaultAsync()
        ?? new RealmLifts(0, null, null, null);

    /// <summary>
    /// Whether the realm counts the experience it pays: from its first full reset, or from the first lift of its cap. A lift in
    /// a realm that didn't count would otherwise give the new levels to whoever wrote them in their save.
    /// </summary>
    public static Task<bool> CountsAsync(ApplicationDbContext context, Guid gameInstanceId) =>
        context.GameInstances.AnyAsync(g => g.Id == gameInstanceId && (g.FullResetSeason > 0 || g.LevelLifts > 0));

    /// <summary>
    /// Lifts the realm's cap for the fall of a world's last lord, and notes what every player had been paid by then: a level
    /// past the old cap is bought only with what is paid after (<see cref="CharacterProgression.MostHeld"/>). A later fall of
    /// the same lord changes nothing, and one while the setting is off lifts nothing until it is called again with it on. Call it in the realm's turn (<see cref="RealmLock"/>), with the fall.
    /// </summary>
    /// <param name="lift">Which: <see cref="Sovereign"/>, <see cref="LordOfDeath"/> or <see cref="JudgingLight"/>.</param>
    /// <returns>Whether the cap rose.</returns>
    public static async Task<bool> LiftAsync(ApplicationDbContext context, ISessionLog sessionLog, LevelCapSettings settings,
        Guid gameInstanceId, int lift, DateTime at)
    {
        if (!settings.Lifts || lift < 1 || lift > CharacterProgression.MostLifts) return false;

        return await Concurrency.RetryAsync(context, async () =>
        {
            var realm = await context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId);
            if (realm == null) return false;
            if (context.Entry(realm).State == EntityState.Unchanged) await context.Entry(realm).ReloadAsync();
            // Raised by a try whose save lost a race for a purse: still to be saved.
            int had = context.Entry(realm).Property(g => g.LevelLifts).OriginalValue;
            if (had >= lift) return false;

            // A purse made after this has no note, which reads as nothing paid by then.
            await Concurrency.RefreshAsync<PlayerGold>(context, g => g.GameInstanceId == gameInstanceId);
            var purses = await context.PlayerGold.Where(g => g.GameInstanceId == gameInstanceId).ToListAsync();
            bool counted = realm.FullResetSeason > 0 || had > 0;
            if (!counted)
            {
                // Nothing was counted here until now, so everyone may keep what they have, up to the cap they had it under.
                var members = await context.PlayerGameData.Where(p => p.GameInstanceId == gameInstanceId).Select(p => p.UserId).Distinct().ToListAsync();
                foreach (var user in members.Except(purses.Select(p => p.UserId)).ToList())
                {
                    var made = context.PlayerGold.Local.FirstOrDefault(g => g.GameInstanceId == gameInstanceId && g.UserId == user);
                    if (made == null) context.PlayerGold.Add(made = new PlayerGold { GameInstanceId = gameInstanceId, UserId = user });
                    purses.Add(made);
                }
                foreach (var purse in purses)
                    purse.ExperienceEarned = CharacterProgression.CumulativeExperienceFor(CharacterProgression.FirstCap);
            }
            foreach (var purse in purses)
                for (int step = had + 1; step <= lift; step++)
                    purse.NoteLift(step, purse.ExperienceEarned);

            realm.LevelLifts = lift;
            if (had < 1) realm.LevelLift1At = at;
            if (had < 2 && lift >= 2) realm.LevelLift2At = at;
            if (lift >= 3) realm.LevelLift3At = at;
            await context.SaveChangesAsync();
            sessionLog.Log("LEVEL-CAP", $"instance={gameInstanceId} season={realm.SeasonNumber} lift={lift} cap={CharacterProgression.CapFor(lift)}");
            return true;
        });
    }
}
