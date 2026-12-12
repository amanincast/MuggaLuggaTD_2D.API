using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Gear balance (shared 2.15.0, Mike 2026-12-12): health lines roll at a base of 20, not 40
    /// (ItemAttributeRoller.HealthBaseMax), so every one already rolled is halved and keeps its place in its range. Data only,
    /// wherever an item is stored: the ledger (the truth a save is written back to), the Bazaar's copies, stored saves, open
    /// runs' planned drops and auto reports. A gem's health line is left alone. After RerollLeakedGemLines, which makes
    /// health lines at the old base. Run once; not reversible exactly (values are rounded), so Down does nothing.
    /// <para>Stop the old API before this runs, as for the one before: it still rolls at the old base.</para>
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261212070000_HalveGearHealth")]
    public partial class HalveGearHealth : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION ml_is_health(line jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE AS $f$
  SELECT COALESCE(line ->> 'Type', line ->> 'type', '') IN ('0', 'Health')
     AND COALESCE(line ->> 'Gem', line ->> 'gem', '') = ''
     AND jsonb_typeof(COALESCE(line -> 'Value', line -> 'value')) = 'number'
$f$;

-- One item, in either casing (a run's drops write camelCase, everything else PascalCase).
CREATE OR REPLACE FUNCTION ml_halve_health(item jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $f$
  WITH k AS (
    SELECT CASE WHEN item ? 'ExplicitAttributes' THEN 'ExplicitAttributes' ELSE 'explicitAttributes' END AS arr,
           CASE WHEN item ? 'ExplicitAttributes' THEN 'Value' ELSE 'value' END AS val)
  SELECT CASE WHEN jsonb_typeof(item -> k.arr) = 'array' AND jsonb_array_length(item -> k.arr) > 0 THEN
    jsonb_set(item, ARRAY[k.arr], (
      SELECT jsonb_agg(CASE WHEN ml_is_health(e)
                            THEN jsonb_set(e, ARRAY[k.val], to_jsonb(trim_scale(round((e ->> k.val)::numeric / 2, 4))))
                            ELSE e END ORDER BY o)
      FROM jsonb_array_elements(item -> k.arr) WITH ORDINALITY AS x(e, o)))
  ELSE item END
  FROM k
$f$;

CREATE OR REPLACE FUNCTION ml_has_health(item jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE AS $f$
  SELECT EXISTS (SELECT 1 FROM jsonb_array_elements(
    CASE WHEN jsonb_typeof(COALESCE(item -> 'ExplicitAttributes', item -> 'explicitAttributes')) = 'array'
         THEN COALESCE(item -> 'ExplicitAttributes', item -> 'explicitAttributes') ELSE '[]'::jsonb END) l WHERE ml_is_health(l))
$f$;

-- The ledger: every granted item, as text.
UPDATE ""ItemGrants"" SET ""ItemJson"" = ml_halve_health(""ItemJson""::jsonb)::text
WHERE CASE WHEN ""ItemJson"" LIKE '{%' THEN ml_has_health(""ItemJson""::jsonb) ELSE false END;

-- The Bazaar's copy of a listed piece.
UPDATE ""MarketplaceListings"" SET ""ItemData"" = ml_halve_health(""ItemData"") WHERE ml_has_health(""ItemData"");

-- Stored saves: their inventory.
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{InventoryItems}', (
    SELECT jsonb_agg(ml_halve_health(i) ORDER BY o) FROM jsonb_array_elements(""GameData"" -> 'InventoryItems') WITH ORDINALITY AS x(i, o)))
WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(""GameData"" -> 'InventoryItems') = 'array'
              THEN ""GameData"" -> 'InventoryItems' ELSE '[]'::jsonb END) i WHERE ml_has_health(i));

-- Runs not claimed yet: their planned drops.
UPDATE ""PveRuns"" SET ""DropsJson"" = (
    SELECT jsonb_agg(CASE WHEN jsonb_typeof(d -> 'item') = 'object' THEN jsonb_set(d, '{item}', ml_halve_health(d -> 'item')) ELSE d END ORDER BY o)
    FROM jsonb_array_elements(""DropsJson""::jsonb) WITH ORDINALITY AS x(d, o))::text
WHERE CASE WHEN ""ClaimedAt"" IS NULL AND ""DropsJson"" LIKE '[{%'
      THEN EXISTS (SELECT 1 FROM jsonb_array_elements(""DropsJson""::jsonb) d WHERE ml_has_health(d -> 'item')) ELSE false END;

-- Auto reports: the client takes their pieces from here.
UPDATE ""AutoFightReports"" SET ""ItemsJson"" = (
    SELECT jsonb_agg(ml_halve_health(i) ORDER BY o) FROM jsonb_array_elements(""ItemsJson""::jsonb) WITH ORDINALITY AS x(i, o))::text
WHERE CASE WHEN ""ItemsJson"" LIKE '[{%'
      THEN EXISTS (SELECT 1 FROM jsonb_array_elements(""ItemsJson""::jsonb) i WHERE ml_has_health(i)) ELSE false END;

DROP FUNCTION ml_has_health(jsonb);
DROP FUNCTION ml_halve_health(jsonb);
DROP FUNCTION ml_is_health(jsonb);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
