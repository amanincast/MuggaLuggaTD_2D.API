using System;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>The sky over a region in an hour (docs/design/dynamic-weather.md). A look only: nothing in play reads it.</summary>
    public enum WeatherKind
    {
        Clear = 0,
        Overcast = 1,
        Rain = 2,
        Snow = 3,
        /// <summary>Light fog: a few banks of mist lying on the land.</summary>
        Fog = 4,

        /// <summary>The season's drift carried sideways: petals, leaves, the desert's dust, the volcano's ash.</summary>
        Wind = 5,

        /// <summary>Heavy rain and lightning. Starts only with the Storm condition.</summary>
        Storm = 6,

        /// <summary>A storm where it snows: the green lands in winter, and the Highland.</summary>
        Blizzard = 7,

        /// <summary>Heavy fog: banks thick and many, the land half hidden (Mike, 2026-12-05: "both light fog and heavy fog").</summary>
        HeavyFog = 8,
    }

    /// <summary>The four seasons, northern, as the client's dressing names them.</summary>
    public enum WeatherSeason
    {
        Winter = 0,
        Spring = 1,
        Summer = 2,
        Harvest = 3,
    }

    /// <summary>
    /// Dynamic weather (pixellab-month-1 #12, ClickUp T5; Mike 2026-12-05): each region's weather is rolled each hour from
    /// the realm, the region and the hour, so every player in a realm sees the same sky, and nothing is stored or sent.
    /// The same pattern as <see cref="RegionConditionRules"/>, on its clock (<see cref="HarassmentRules.HourOf"/>).
    ///
    /// <para>Clear weather is the likeliest (Mike: "weight clear weather more heavily"). A storm starts only with the Storm
    /// condition, so the storm a player is told about is the one they see; but any weather, a storm too, can run on into
    /// the next hours by <see cref="KeepChanceOutOfHundred"/> (Mike: "a storm can last hours, but we'll roll for it").
    /// The hours a storm runs on after its condition has gone are a look only: the travel effect stays the condition's.</para>
    ///
    /// <para>Changes no result the server resolves, so it does not move <c>SharedContract.Version</c>.</para>
    /// </summary>
    public static class WeatherRules
    {
        /// <summary>The chance, out of 100, that a region keeps last hour's weather rather than rolling again (tune).</summary>
        public const int KeepChanceOutOfHundred = 40;

        /// <summary>Weather runs on for at most this many hours past the hour it was rolled in (keeps the look-back short).</summary>
        public const int LongestRunOn = 5;

        /// <summary>The kinds a biome's table rolls, in the order of <see cref="Weights"/>'s numbers.</summary>
        public static readonly WeatherKind[] Rolled =
        {
            WeatherKind.Clear, WeatherKind.Overcast, WeatherKind.Rain, WeatherKind.Snow, WeatherKind.Fog, WeatherKind.Wind,
            WeatherKind.HeavyFog,
        };

        /// <summary>Whether the biome's look changes with the seasons (the desert and the volcano do not).</summary>
        public static bool HasSeasons(BiomeType biome) => biome != BiomeType.Desert && biome != BiomeType.Volcanic;

        /// <summary>Whether it snows rather than rains: the green lands in winter, and the Highland all year.</summary>
        public static bool Snows(BiomeType biome, WeatherSeason season) =>
            biome == BiomeType.Highland || (HasSeasons(biome) && season == WeatherSeason.Winter);

        /// <summary>
        /// A biome's weights out of 100 for an hour's roll, in the order of <see cref="Rolled"/>: clear, overcast, rain,
        /// snow, light fog, wind, heavy fog (a third or so of each biome's fog). Summer is the spec's table (§2.2); the season shifts it (§2.4). Always sums to 100.
        /// </summary>
        public static int[] Weights(BiomeType biome, WeatherSeason season)
        {
            int[] w = biome switch
            {
                BiomeType.Grassland => new[] { 65, 12, 12, 0, 3, 7, 1 },
                BiomeType.Forest => new[] { 58, 12, 16, 0, 7, 4, 3 },
                BiomeType.Lakeland => new[] { 58, 12, 12, 0, 9, 4, 5 },
                BiomeType.Swamp => new[] { 55, 12, 14, 0, 11, 0, 8 },
                BiomeType.Highland => new[] { 58, 12, 0, 20, 4, 4, 2 },
                BiomeType.Desert => new[] { 85, 0, 3, 0, 0, 12, 0 },
                BiomeType.Volcanic => new[] { 70, 18, 0, 0, 0, 12, 0 },
                _ => new[] { 65, 12, 12, 0, 3, 7, 1 },
            };
            if (!HasSeasons(biome)) return w;

            const int clear = 0, overcast = 1, rain = 2, snow = 3, fog = 4, wind = 5, heavyFog = 6;
            void Move(int from, int to, int amount)
            {
                amount = Math.Min(amount, w[from]);
                w[from] -= amount;
                w[to] += amount;
            }

            switch (season)
            {
                case WeatherSeason.Winter:
                    Move(rain, snow, w[rain]);          // rain falls as snow
                    Move(clear, overcast, 4);           // greyer
                    Move(wind, overcast, w[wind] / 2);  // less wind
                    break;
                case WeatherSeason.Spring:
                    Move(clear, rain, 5);               // showers
                    break;
                case WeatherSeason.Harvest:
                    Move(clear, fog, 3);                // misty mornings
                    Move(clear, heavyFog, 1);           // and now and then a thick one
                    Move(clear, wind, 3);               // leaves on the wind
                    break;
            }
            return w;
        }

        /// <summary>The storm that falls in this land and season: a blizzard where it snows.</summary>
        public static WeatherKind StormFor(BiomeType biome, WeatherSeason season) =>
            Snows(biome, season) ? WeatherKind.Blizzard : WeatherKind.Storm;

        /// <summary>
        /// The region's weather in an hour. <paramref name="conditionAt"/> gives the region's condition in an hour (this
        /// one and up to <see cref="LongestRunOn"/> before it), as <see cref="RegionConditionRules"/> works it out; null
        /// means no conditions at all. Pure: the same arguments give the same weather on the server and every client.
        /// </summary>
        public static WeatherKind Of(string realmId, string regionId, BiomeType biome, WeatherSeason season, long hour,
            Func<long, RegionCondition> conditionAt)
            => At(Key(realmId, regionId), biome, season, hour, conditionAt, 0);

        private static WeatherKind At(string key, BiomeType biome, WeatherSeason season, long hour,
            Func<long, RegionCondition> conditionAt, int depth)
        {
            if (conditionAt != null && conditionAt(hour) == RegionCondition.Storm) return StormFor(biome, season);
            if (depth < LongestRunOn && Roll(key, hour, "keep", 100) < (ulong)KeepChanceOutOfHundred)
                return Settle(At(key, biome, season, hour - 1, conditionAt, depth + 1), biome, season);
            return Table(key, biome, season, hour);
        }

        /// <summary>An hour's fresh roll on the biome's table, ignoring the hour before and any storm.</summary>
        public static WeatherKind Table(string realmId, string regionId, BiomeType biome, WeatherSeason season, long hour)
            => Table(Key(realmId, regionId), biome, season, hour);

        private static WeatherKind Table(string key, BiomeType biome, WeatherSeason season, long hour)
        {
            var w = Weights(biome, season);
            int roll = (int)Roll(key, hour, "sky", 100);
            for (int i = 0; i < w.Length; i++)
            {
                if (roll < w[i]) return Rolled[i];
                roll -= w[i];
            }
            return WeatherKind.Clear;
        }

        /// <summary>
        /// Weather carried into an hour, made right for the land and season: a storm stays the storm of its land, and
        /// rain where it snows falls as snow (and the reverse), so a carried kind never contradicts the table.
        /// </summary>
        private static WeatherKind Settle(WeatherKind kind, BiomeType biome, WeatherSeason season)
        {
            bool snows = Snows(biome, season);
            switch (kind)
            {
                case WeatherKind.Storm:
                case WeatherKind.Blizzard:
                    return StormFor(biome, season);
                case WeatherKind.Rain when snows:
                    return WeatherKind.Snow;
                case WeatherKind.Snow when !snows:
                    return WeatherKind.Rain;
                default:
                    return kind;
            }
        }

        /// <summary>Whether the weather is a storm of either kind.</summary>
        public static bool IsStorm(WeatherKind kind) => kind == WeatherKind.Storm || kind == WeatherKind.Blizzard;

        /// <summary>When the hour ends: the next change, as <see cref="RegionConditionRules.HourEnds"/>.</summary>
        public static DateTime HourEnds(DateTime utcNow) => RegionConditionRules.HourEnds(utcNow);

        /// <summary>"Rain", "Blizzard": the weather's name for the dossier.</summary>
        public static string NameOf(WeatherKind kind) => kind switch
        {
            WeatherKind.Overcast => "Overcast",
            WeatherKind.Rain => "Rain",
            WeatherKind.Snow => "Snow",
            WeatherKind.Fog => "Light fog",
            WeatherKind.HeavyFog => "Heavy fog",
            WeatherKind.Wind => "Wind",
            WeatherKind.Storm => "Storm",
            WeatherKind.Blizzard => "Blizzard",
            _ => "Clear",
        };

        private static string Key(string realmId, string regionId) => $"{(realmId ?? "").ToLowerInvariant()}:{regionId}";

        private static ulong Roll(string key, long hour, string what, ulong outOf) =>
            Naming.Hash($"weather:{key}:{hour}:{what}") % outOf;
    }
}
