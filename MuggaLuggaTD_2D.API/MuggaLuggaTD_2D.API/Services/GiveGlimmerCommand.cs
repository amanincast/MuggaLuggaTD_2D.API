using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// <c>give-glimmer --realm "name" --player "name" --amount n [--yes]</c>: gives one player Glimmer, so a tester can run many legs
/// without mining for them first. Without <c>--yes</c> it only says whom it would give it to. Each run gives it again.
/// </summary>
public static class GiveGlimmerCommand
{
    public const string Command = "give-glimmer";

    /// <summary>The most one run gives: a slip of the keyboard is not a fortune.</summary>
    public const int Most = 500;

    public static async Task<int> RunFromCommandLineAsync(IServiceProvider services, string[] args)
    {
        string realm = OpenWorldCommand.Arg(args, "--realm"), player = OpenWorldCommand.Arg(args, "--player");
        if (realm == "" || player == "" || !int.TryParse(OpenWorldCommand.Arg(args, "--amount"), out int amount) || amount < 1 || amount > Most)
        {
            Console.Error.WriteLine($"Use: {Command} --realm <name> --player <name> --amount <1-{Most}> [--yes]");
            return 1;
        }

        using var scope = services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (await OpenWorldCommand.FindOneAsync(context, realm, player) is not var (instance, userId)) return 1;

        var wallet = scope.ServiceProvider.GetRequiredService<MaterialWalletService>();
        async Task<int> HeldAsync() => (await wallet.ReadAsync(instance, userId)).Where(m => m.MaterialName == GlimmerRules.Name).Sum(m => m.Quantity);
        int before = await HeldAsync();
        if (!args.Contains("--yes"))
        {
            Console.WriteLine($"Holds {before} Glimmer. Would give {amount}. Add --yes to do it.");
            return 0;
        }

        await wallet.GrantAsync(instance, userId, new List<MaterialGrant> { new() { MaterialName = GlimmerRules.Name, Quantity = amount } }, "command");
        Console.WriteLine($"Glimmer: {before} -> {await HeldAsync()}.");
        return 0;
    }
}
