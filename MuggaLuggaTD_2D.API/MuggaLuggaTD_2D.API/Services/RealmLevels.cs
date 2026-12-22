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

/// <summary>
/// A realm's level cap this season (worlds-story §5, Unity repo): 30, and 5 more for each core world whose last lord has
/// fallen in it. The one place it is lifted, and asked for.
/// </summary>
public static class RealmLevels
{
    /// <summary>Which lift each world's last lord gives.</summary>
    public const int Sovereign = 1, LordOfDeath = 2, JudgingLight = 3;

    /// <summary>The realm's cap now. A realm that isn't there has the first.</summary>
    public static async Task<long> CapAsync(ApplicationDbContext context, Guid gameInstanceId) =>
        CharacterProgression.CapFor(await context.GameInstances.AsNoTracking()
            .Where(g => g.Id == gameInstanceId).Select(g => g.LevelLifts).FirstOrDefaultAsync());

    /// <summary>The cap that held when a fight was fought at <paramref name="at"/>, which may be before the last lift.</summary>
    public static long CapAt(int lifts, DateTime? liftedAt, DateTime at) =>
        CharacterProgression.CapFor(liftedAt is { } lifted && at < lifted ? lifts - 1 : lifts);

    /// <summary>
    /// Lifts the realm's cap for the fall of a world's last lord, and notes what every player had been paid by then: a level
    /// past the old cap is bought only with what is paid after (<see cref="CharacterProgression.MostHeld"/>). A later fall of
    /// the same lord changes nothing. Call it in the realm's turn (<see cref="RealmLock"/>), with the fall.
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
            foreach (var purse in await context.PlayerGold.Where(g => g.GameInstanceId == gameInstanceId).ToListAsync())
                for (int step = had + 1; step <= lift; step++)
                    purse.NoteLift(step, purse.ExperienceEarned);

            realm.LevelLifts = lift;
            realm.LevelLiftedAt = at;
            await context.SaveChangesAsync();
            sessionLog.Log("LEVEL-CAP", $"instance={gameInstanceId} season={realm.SeasonNumber} lift={lift} cap={CharacterProgression.CapFor(lift)}");
            return true;
        });
    }
}
