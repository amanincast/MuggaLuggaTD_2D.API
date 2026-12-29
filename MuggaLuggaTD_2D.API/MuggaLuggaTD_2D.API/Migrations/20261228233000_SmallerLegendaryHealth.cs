using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Health on gear (shared 2.95.0, Mike 2026-12-28), for gear already owned: a Legendary health line rolls to 1.25 times a Rare one, not
    /// twice, and the rarities above follow (ItemRarityRules.HealthRollScale). Every such line is made smaller by the same share, so it keeps
    /// its place in its range. Rare and below, and a gem's health, are left alone.
    /// <para>Data only, over the same columns as <see cref="EvasionByClass"/>, which runs just before it. <b>Run once</b> (a second run would
    /// shrink them again; the migration history sees to it). Not reversible, and undone in the history alone it would
    /// shrink them twice, so Down refuses: restore the backup instead.</para>
    /// <para>In this order: stop the old API (it would roll the old lines), back up, run this, then start the new API.</para>
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261228233000_SmallerLegendaryHealth")]
    public partial class SmallerLegendaryHealth : Migration
    {
        /// <summary>The two functions, on their own so a test can ask them about one piece.</summary>
        public static string Functions => @"
-- One item, in either casing (planned drops write camelCase and names, everything else PascalCase and numbers).
CREATE OR REPLACE FUNCTION ml_smaller_health(item jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $f$
  WITH k AS (
    SELECT CASE WHEN pascal THEN 'ExplicitAttributes' ELSE 'explicitAttributes' END AS arr,
           CASE WHEN pascal THEN 'Type' ELSE 'type' END AS typ,
           CASE WHEN pascal THEN 'Value' ELSE 'value' END AS val,
           CASE COALESCE(item ->> 'Rarity', item ->> 'rarity', '')
             WHEN '4' THEN 0.625 WHEN 'Legendary' THEN 0.625
             WHEN '5' THEN 0.390625 WHEN 'Riftforged' THEN 0.390625 WHEN '6' THEN 0.390625 WHEN 'GodLike' THEN 0.390625
             WHEN '7' THEN 0.390625 WHEN 'Deathless' THEN 0.390625 WHEN '8' THEN 0.390625 WHEN 'Celestial' THEN 0.390625
             WHEN '9' THEN 0.390625 WHEN 'Infernal' THEN 0.390625 END AS factor
    FROM (SELECT item ? 'ExplicitAttributes' AS pascal) p)
  SELECT CASE WHEN k.factor IS NULL OR jsonb_typeof(item -> k.arr) IS DISTINCT FROM 'array' OR item -> k.arr = '[]'::jsonb THEN item ELSE
    jsonb_set(item, ARRAY[k.arr], (
      SELECT jsonb_agg(CASE WHEN x.e ->> k.typ IN ('0', 'Health') AND jsonb_typeof(x.e -> k.val) = 'number'
                              AND COALESCE(x.e ->> 'Gem', x.e ->> 'gem', '') = ''
                            THEN jsonb_set(x.e, ARRAY[k.val], to_jsonb(trim_scale(round((x.e ->> k.val)::numeric * k.factor, 4))))
                            ELSE x.e END ORDER BY x.o)
      FROM jsonb_array_elements(item -> k.arr) WITH ORDINALITY AS x(e, o))) END
  FROM k
$f$;

-- Every item within a document, however deep.
CREATE OR REPLACE FUNCTION ml_health_within(doc jsonb) RETURNS jsonb LANGUAGE plpgsql IMMUTABLE AS $f$
BEGIN
  IF jsonb_typeof(doc) = 'array' THEN
    RETURN COALESCE((SELECT jsonb_agg(ml_health_within(e) ORDER BY o) FROM jsonb_array_elements(doc) WITH ORDINALITY AS x(e, o)), doc);
  ELSIF jsonb_typeof(doc) = 'object' THEN
    IF doc ? 'ExplicitAttributes' OR doc ? 'explicitAttributes' THEN RETURN ml_smaller_health(doc); END IF;
    RETURN COALESCE((SELECT jsonb_object_agg(key, ml_health_within(value)) FROM jsonb_each(doc)), doc);
  END IF;
  RETURN doc;
END $f$;
";

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Functions + EvasionByClass.Everywhere("ml_health_within") + @"
DROP FUNCTION ml_health_within(jsonb);
DROP FUNCTION ml_smaller_health(jsonb);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new System.NotSupportedException("SmallerLegendaryHealth can't be undone: restore the backup taken before it.");
        }
    }
}
