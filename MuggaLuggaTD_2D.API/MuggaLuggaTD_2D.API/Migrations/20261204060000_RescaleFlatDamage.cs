using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Gear balance (shared 1.99.0, Mike 2026-12-04): flat damage attributes now roll at a base of 1.5, not 5, so every
    /// one already rolled is multiplied by 0.3 (ItemAttributeRoller.FlatDamageRescale) and keeps its place in its range.
    /// Data only, run once by `migrate`: the ledger (the truth a save is written back to), the Bazaar's copies, stored
    /// saves (garrison and PvP power read them) and the planned drops of runs still open. Other attributes, and the
    /// rarity and tier, are untouched. Not reversible exactly (values are rounded to 4 places), so Down does nothing.
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261204060000_RescaleFlatDamage")]
    public partial class RescaleFlatDamage : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION ml_rescale_flat_damage(item jsonb, arr text, typ text, val text) RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $f$
  SELECT CASE WHEN jsonb_typeof(item -> arr) = 'array' THEN
    jsonb_set(item, ARRAY[arr], COALESCE((
      SELECT jsonb_agg(CASE WHEN (e ->> typ) IN ('10', 'AffinityDamageFlat') AND jsonb_typeof(e -> val) = 'number'
                            THEN jsonb_set(e, ARRAY[val], to_jsonb(round((e ->> val)::numeric * 0.3, 4)))
                            ELSE e END ORDER BY o)
      FROM jsonb_array_elements(item -> arr) WITH ORDINALITY AS x(e, o)), '[]'::jsonb))
  ELSE item END
$f$;

-- The ledger: every granted item, as text.
UPDATE ""ItemGrants"" SET ""ItemJson"" = ml_rescale_flat_damage(""ItemJson""::jsonb, 'ExplicitAttributes', 'Type', 'Value')::text
WHERE ""ItemJson""::jsonb -> 'ExplicitAttributes' @> '[{""Type"": 10}]';

-- The Bazaar's copy of a listed piece.
UPDATE ""MarketplaceListings"" SET ""ItemData"" = ml_rescale_flat_damage(""ItemData"", 'ExplicitAttributes', 'Type', 'Value')
WHERE ""ItemData"" -> 'ExplicitAttributes' @> '[{""Type"": 10}]';

-- Stored saves: their inventory (garrison, raid and PvP power are priced from these).
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{InventoryItems}', (
    SELECT COALESCE(jsonb_agg(ml_rescale_flat_damage(i, 'ExplicitAttributes', 'Type', 'Value') ORDER BY o), '[]'::jsonb)
    FROM jsonb_array_elements(""GameData"" -> 'InventoryItems') WITH ORDINALITY AS x(i, o)))
WHERE jsonb_typeof(""GameData"" -> 'InventoryItems') = 'array'
  AND EXISTS (SELECT 1 FROM jsonb_array_elements(""GameData"" -> 'InventoryItems') i WHERE i -> 'ExplicitAttributes' @> '[{""Type"": 10}]');

-- Runs still open: their planned drops (camelCase, System.Text.Json web defaults).
UPDATE ""PveRuns"" SET ""DropsJson"" = (
    SELECT COALESCE(jsonb_agg(CASE WHEN jsonb_typeof(d -> 'item') = 'object'
                                   THEN jsonb_set(d, '{item}', ml_rescale_flat_damage(d -> 'item', 'explicitAttributes', 'type', 'value'))
                                   ELSE d END ORDER BY o), '[]'::jsonb)
    FROM jsonb_array_elements(""DropsJson""::jsonb) WITH ORDINALITY AS x(d, o))::text
WHERE ""DropsJson"" IS NOT NULL AND ""DropsJson"" LIKE '[%' AND ""DropsJson"" LIKE '%""type"":10%';

DROP FUNCTION ml_rescale_flat_damage(jsonb, text, text, text);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
