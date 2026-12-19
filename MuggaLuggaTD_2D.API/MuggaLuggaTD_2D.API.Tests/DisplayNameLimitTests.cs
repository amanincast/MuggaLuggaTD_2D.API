using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.DependencyInjection;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>A player's name is shown to the whole realm and kept in its map, so the server limits it wherever one is set.</summary>
public class DisplayNameLimitTests
{
    private static bool IsTaken(object request)
    {
        // The check [ApiController] makes of a request's body before the controller sees it.
        var services = new ServiceCollection().AddLogging().AddMvcCore().AddDataAnnotations().Services.BuildServiceProvider();
        var context = new ActionContext();
        services.GetRequiredService<IObjectModelValidator>().Validate(context, null, "", request);
        return context.ModelState.IsValid;
    }

    [Theory]
    [InlineData(ApplicationUser.LongestDisplayName, true)]
    [InlineData(ApplicationUser.LongestDisplayName + 1, false)]
    public void ALongerNameIsRefused_AtSignUpAndInTheProfile(int length, bool taken)
    {
        string name = new('x', length);
        Assert.Equal(taken, IsTaken(new RegisterRequest("a@b.co", "secret1", "ann", name)));
        Assert.Equal(taken, IsTaken(new UpdateProfileRequest(name)));
    }

    [Fact]
    public void NoNameIsFine() => Assert.True(IsTaken(new UpdateProfileRequest(null)) && IsTaken(new RegisterRequest("a@b.co", "secret1", "ann")));
}
