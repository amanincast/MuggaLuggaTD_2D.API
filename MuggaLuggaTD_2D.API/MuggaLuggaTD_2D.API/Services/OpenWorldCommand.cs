using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// <c>open-world --world earth --realm "name" --player "name" [--yes]</c>: opens another world to one player, for testing it
/// before their Envoy would. Without <c>--yes</c> it only says whom it would open it to, and it refuses more than one match.
/// </summary>
public static class OpenWorldCommand
{
    public const string Command = "open-world";

    public static async Task<int> RunFromCommandLineAsync(IServiceProvider services, string[] args)
    {
        string world = Arg(args, "--world"), realm = Arg(args, "--realm"), player = Arg(args, "--player");
        var info = OtherWorldRules.All.FirstOrDefault(w => w.KeepsUnlock && w.Key == world);
        if (info == null || realm == "" || player == "")
        {
            Console.Error.WriteLine($"Use: {Command} --world <{string.Join("|", OtherWorldRules.All.Where(w => w.KeepsUnlock).Select(w => w.Key))}> --realm <name> --player <name> [--yes]");
            return 1;
        }

        using var scope = services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (await FindOneAsync(context, realm, player) is not var (instance, userId)) return 1;
        if (!args.Contains("--yes"))
        {
            Console.WriteLine($"Would open {info.Key} to this player. Add --yes to do it.");
            return 0;
        }

        bool opened = await scope.ServiceProvider.GetRequiredService<OtherWorldService>()
            .UnlockAsync(instance, userId, info.World, "command");
        Console.WriteLine(opened ? $"Opened {info.Key}." : $"{info.Key} was open already.");
        return 0;
    }

    internal static string Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1].Trim().ToLowerInvariant() : "";
    }

    /// <summary>The one player of that name in that realm, said aloud; null (and why) when there is none, or more than one.</summary>
    internal static async Task<(Guid Realm, string UserId)?> FindOneAsync(ApplicationDbContext context, string realm, string player)
    {
        var found = await context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstance.Name.ToLower() == realm
                        && (p.User.DisplayName!.ToLower() == player || p.User.UserName!.ToLower() == player))
            .Select(p => new { p.GameInstanceId, Realm = p.GameInstance.Name, p.UserId, Name = p.User.DisplayName ?? p.User.UserName })
            .ToListAsync();
        foreach (var f in found) Console.WriteLine($"{f.Name} ({f.UserId}) in {f.Realm} ({f.GameInstanceId})");
        if (found.Count == 1) return (found[0].GameInstanceId, found[0].UserId);
        Console.Error.WriteLine(found.Count == 0 ? "No such player in that realm." : "More than one match: nothing was changed.");
        return null;
    }
}
