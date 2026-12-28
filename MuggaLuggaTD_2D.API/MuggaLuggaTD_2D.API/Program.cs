using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

// `online [--minutes N]`: who is in each realm now, read from the live server's presence file (run it with
// docker compose exec, inside that container). Before anything is built: it needs no services. See PresenceReport.
if (args.Contains(PresenceReport.Command))
    return await PresenceReport.RunFromCommandLineAsync(args);

var builder = WebApplication.CreateBuilder(args);

// Add DbContext with PostgreSQL
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// Add Identity
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequiredLength = 6;
    options.User.RequireUniqueEmail = true;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// Add JWT Authentication
var jwtKey = builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key not configured");
var key = Encoding.ASCII.GetBytes(jwtKey);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = true,
        ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidateAudience = true,
        ValidAudience = builder.Configuration["Jwt:Audience"],
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;
            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/game"))
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        }
    };
});

// Closes a finished season before it is written to, and answers a game still in the last one (season-reset.md §5).
builder.Services.AddControllers(options => options.Filters.Add<SeasonBellFilter>());
builder.Services.AddSignalR();

// Authoritative game content, read from GameContent/ once at startup.
builder.Services.AddSingleton<IGameContentProvider, GameContentProvider>();

// Server-side conquest resolution (see WorldRaidService / WorldPveService).
builder.Services.AddScoped<WorldRaidService>();
builder.Services.AddScoped<WorldGarrisonService>();
builder.Services.AddSingleton(RiftSettings.From(builder.Configuration));
builder.Services.AddSingleton(SeasonSettings.From(builder.Configuration));
builder.Services.AddScoped<WorldPveService>();
builder.Services.AddScoped<BossFightRecordService>();
builder.Services.AddScoped<FightRecordService>();

// The server owns world generation now: a region is validated by regenerating it from its seed,
// which only works if the server is the one that decided the seed.
builder.Services.AddScoped<WorldProvisioningService>();
builder.Services.AddScoped<SeasonResetService>();
builder.Services.AddScoped<SeasonScoreService>();
builder.Services.AddScoped<WarLogService>();
builder.Services.AddScoped<LetterService>();
builder.Services.AddScoped<FriendLetters>();
builder.Services.AddScoped<SocialPartyService>();
builder.Services.AddScoped<MaterialWalletService>();
builder.Services.AddScoped<ItemLedgerService>();
builder.Services.AddScoped<GoldService>();
builder.Services.AddScoped<TavernService>();
builder.Services.AddScoped<BazaarService>();
builder.Services.AddScoped<FirstStepsService>();
builder.Services.AddScoped<QuestService>();
builder.Services.AddScoped<HiringService>();
builder.Services.AddScoped<FortifyService>();
builder.Services.AddScoped<RegionBuildService>();
builder.Services.AddScoped<HuntService>();
builder.Services.AddScoped<RegionTendingService>();
builder.Services.Configure<TroubleOptions>(builder.Configuration.GetSection("Trouble"));
builder.Services.AddScoped<TalentService>();
builder.Services.AddScoped<PartyService>();
builder.Services.AddScoped<OtherWorldService>();
builder.Services.AddScoped<EnvoyService>();
builder.Services.AddScoped<DelveService>();
builder.Services.AddScoped<RiftbornWorldService>();
builder.Services.AddSingleton(SovereignSettings.From(builder.Configuration));
builder.Services.AddSingleton(LevelCapSettings.From(builder.Configuration));
builder.Services.AddScoped<SovereignService>();
builder.Services.AddSingleton(UnderworldSettings.From(builder.Configuration));
builder.Services.AddScoped<UnderworldService>();
builder.Services.AddSingleton(FurnaceSettings.From(builder.Configuration));
builder.Services.AddScoped<FurnaceService>();
builder.Services.AddScoped<AutoFightService>();
builder.Services.AddScoped<GuardService>();
builder.Services.AddScoped<WorldSiegeService>();
builder.Services.AddScoped<BaseSiegeEndings>();
builder.Services.AddScoped<BaseSiegeService>();
builder.Services.AddScoped<FactionService>();
builder.Services.AddSingleton(TimeProvider.System);
// The one thing in the game that runs on a clock: freezing a besieged region's hold when muster closes.
builder.Services.AddHostedService<SiegeScheduler>();

// Reviewable per-session diagnostics log (off unless Diagnostics:SessionLog is true).
builder.Services.AddSingleton<ISessionLog, SessionLog>();
builder.Services.AddScoped<PlayerSaveValidator>();
builder.Services.AddScoped<PlaytestSeeder>();
builder.Services.AddScoped<InviteCodeService>();
builder.Services.AddScoped<RealmMembershipService>();
builder.Services.AddScoped<RealmDepartureService>();
builder.Services.AddScoped<RealmGoalService>();
builder.Services.AddScoped<RiftService>();
builder.Services.AddScoped<HordeReturnService>();
builder.Services.AddScoped<BountyService>();
builder.Services.AddScoped<TreasureMapService>();
builder.Services.AddScoped<ForgeService>();
builder.Services.AddSingleton<DelversBoardCache>();
builder.Services.AddSingleton<AshLineBoardCache>();
builder.Services.AddScoped<LeaderboardService>();
builder.Services.AddScoped<TrialService>();
builder.Services.AddSingleton(new RealmPresence(RealmPresence.DefaultSnapshotPath));

// Co-op: two friends on one leg of the delve (design co-op). The rooms live in memory; the runs are the record.
builder.Services.AddSingleton(CoopSettings.From(builder.Configuration));
builder.Services.AddSingleton<CoopRooms>();
builder.Services.AddScoped<CoopService>();
builder.Services.AddHostedService<CoopSweeper>();

// Hardening 8: per-player token buckets, with every refusal tallied for review (RateLimits).
builder.Services.AddSingleton<RateLimitTally>();
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = RateLimits.Create(
        builder.Configuration.GetValue("RateLimits:General", RateLimits.GeneralTokens),
        builder.Configuration.GetValue("RateLimits:Trade", RateLimits.TradeTokens),
        builder.Configuration.GetValue("RateLimits:Build", RateLimits.BuildTokens));
    options.OnRejected = async (rejected, token) =>
    {
        var http = rejected.HttpContext;
        http.RequestServices.GetRequiredService<RateLimitTally>().Add(http);
        var retry = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : RateLimits.Period;
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString();
        await http.Response.WriteAsJsonAsync(new { success = false, message = RateLimits.Refused, errors = new[] { RateLimits.Refused } }, token);
    };
});
builder.Services.AddEndpointsApiExplorer();

// Configure Swagger with JWT support
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "MuggaLuggaTD 2D API",
        Version = "v1",
        Description = "Game API for user authentication and game state management"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token.",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// `dotnet run -- seed-playtest --user <name>`: build a ready-to-play test realm and exit, instead of
// serving. Development only - it grants gold, materials and a legendary out of thin air.
if (args.Contains(PlaytestSeeder.Command))
{
    if (!app.Environment.IsDevelopment())
    {
        Console.Error.WriteLine($"{PlaytestSeeder.Command} runs in Development only.");
        return 1;
    }

    return await PlaytestSeeder.RunFromCommandLineAsync(app.Services, args);
}

// `migrate`: apply pending EF migrations and exit. Startup never migrates on its own; a deploy runs
// this first (`docker compose run --rm api migrate`), so a schema change is a step someone took.
if (args.Contains("migrate"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
    await db.Database.MigrateAsync();
    Console.WriteLine(pending.Count == 0 ? "No pending migrations." : $"Applied {pending.Count}: {string.Join(", ", pending)}");
    return 0;
}

// `invite-codes ...`: mint, list or revoke invite codes and exit (any environment - it is how the
// server gets its codes). See InviteCodeService.
if (args.Contains(InviteCodeService.Command))
    return await InviteCodeService.RunFromCommandLineAsync(app.Services, args);

// `take-off-wrong-gear [--dry-run]`: one-off at a release, with the API stopped. See WrongClassGear.
if (args.Contains(WrongClassGear.Command))
    return await WrongClassGear.RunFromCommandLineAsync(app.Services, args);

// `open-world --world earth --realm <name> --player <name> [--yes]`: see OpenWorldCommand.
if (args.Contains(OpenWorldCommand.Command))
    return await OpenWorldCommand.RunFromCommandLineAsync(app.Services, args);

// `give-glimmer --realm <name> --player <name> --amount <n> [--yes]`: see GiveGlimmerCommand.
if (args.Contains(GiveGlimmerCommand.Command))
    return await GiveGlimmerCommand.RunFromCommandLineAsync(app.Services, args);

// `rate-limits [--days n]`: prints the refusals tallied, for reviewing the limits (Hardening 8).
if (args.Contains(RateLimits.Command))
    return await RateLimits.RunFromCommandLineAsync(app.Services, args);

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Behind the server's edge Caddy, which terminates TLS: trust its X-Forwarded-* headers so the app
// knows the request was HTTPS (and does not redirect it again). Caddy reaches the container over the
// private Docker network, so the known proxy list is cleared rather than pinned to an address.
var forwarded = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                       Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
};
forwarded.KnownNetworks.Clear();
forwarded.KnownProxies.Clear();
app.UseForwardedHeaders(forwarded);

app.UseHttpsRedirection();

app.UseMiddleware<ClientVersionGate>();
app.UseWebSockets();

app.UseAuthentication();
// After authentication, so a player is limited by who they are rather than by their address.
app.UseRateLimiter();
app.UseAuthorization();
// After authorization: only a signed-in player who named a realm is stamped as seen there (bases B3c).
app.UseMiddleware<PresenceStamp>();

app.MapControllers();
app.MapHub<GameHub>("/hubs/game");
app.MapCoopRelay();
app.MapGet("/healthz", () => Results.Text("healthy")).AllowAnonymous();

// A fresh server holds nobody: blank the presence file the last process left (RealmPresence).
app.Lifetime.ApplicationStarted.Register(() => app.Services.GetRequiredService<RealmPresence>().ServerStarted());

// The Underworld's level 25 is only as good as the levels saved, which are held to what was earned once a realm's cap can lift.
if (app.Services.GetRequiredService<UnderworldSettings>().Open && !app.Services.GetRequiredService<LevelCapSettings>().Lifts)
    app.Logger.LogWarning("Underworld:Open is on without LevelCap:Lifts: turn both on together.");

app.Run();
return 0;
