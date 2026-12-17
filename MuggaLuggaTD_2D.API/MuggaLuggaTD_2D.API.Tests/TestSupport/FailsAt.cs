using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MuggaLuggaTD_2D.API.Tests.TestSupport;

/// <summary>Counts saves, and makes one of them fail: the server stopping there, or what <paramref name="with"/> says.</summary>
public sealed class FailsAt(int save, Func<Exception>? with = null) : SaveChangesInterceptor
{
    public int Saves { get; private set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken token = default) =>
        ++Saves == save ? throw (with?.Invoke() ?? new InvalidOperationException("the server stopped")) : new(result);
}
