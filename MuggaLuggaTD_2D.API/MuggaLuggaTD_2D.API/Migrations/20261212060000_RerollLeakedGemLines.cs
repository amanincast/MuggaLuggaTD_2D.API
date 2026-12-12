using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Gear balance (shared 2.15.0, Mike 2026-12-12): rings, bracelets, amulets and capes had rolled the two lines only a gem
    /// gives (4 damage %, 5 cooldown %), so each such line without a gem becomes an ordinary one. Data only.
    /// <para>Its value is scaled by the new line's base over the old one's (10), so it keeps its place in its range. What it
    /// becomes is read from a hash of the item's own id, so every stored copy of a piece becomes the same thing: the ledger
    /// (the truth a save is written back to), the Bazaar's copies, stored saves, open runs' planned drops and auto reports.
    /// A type the piece already has is skipped (only element lines may repeat), and of two lines the second takes the next
    /// type. A second run finds nothing. Not reversible, so Down does nothing.</para>
    /// <para>Stop the old API before this runs: it still rolls such lines, and would write back rows it had already read.</para>
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261212060000_RerollLeakedGemLines")]
    public partial class RerollLeakedGemLines : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION ml_is_leaked(line jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE AS $f$
  SELECT COALESCE(line ->> 'Type', line ->> 'type', '') IN ('4', '5', 'DamagePercent', 'CooldownPercent')
     AND COALESCE(line ->> 'Gem', line ->> 'gem', '') = ''
     AND jsonb_typeof(COALESCE(line -> 'Value', line -> 'value')) = 'number'
$f$;

-- One item, in either casing (the ledger, saves, the Bazaar and reports write 'Type'; a run's drops write 'type').
CREATE OR REPLACE FUNCTION ml_reroll_leaked(item jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $f$
  WITH k AS (
    SELECT CASE WHEN item ? 'ExplicitAttributes' THEN 'ExplicitAttributes' ELSE 'explicitAttributes' END AS arr,
           CASE WHEN item ? 'ExplicitAttributes' THEN 'Type' ELSE 'type' END AS typ,
           CASE WHEN item ? 'ExplicitAttributes' THEN 'Value' ELSE 'value' END AS val,
           CASE WHEN item ? 'ExplicitAttributes' THEN 'AffinityType' ELSE 'affinityType' END AS aff,
           COALESCE(item ->> 'Id', item ->> 'id', '') AS id),
  lines AS (
    SELECT e, o, ml_is_leaked(e) AS bad
    FROM k, jsonb_array_elements(CASE WHEN jsonb_typeof(item -> k.arr) = 'array' THEN item -> k.arr ELSE '[]'::jsonb END) WITH ORDINALITY AS x(e, o)),
  -- Every ordinary line: its number, name, base (ItemAttributeRoller.GetBaseMaxValue) and whether it may repeat.
  kinds(n, name, base, element) AS (VALUES
    (0, 'Health', 40, false), (1, 'IncreasedDefensePercent', 5, false), (2, 'EvasionFlat', 20, false), (3, 'EvasionPercent', 3, false),
    (10, 'AffinityDamageFlat', 1.5, true), (11, 'AffinityDefenseFlat', 10, true),
    (12, 'AffinityDamagePercent', 3, true), (13, 'AffinityDefensePercent', 5, true)),
  picks AS (
    SELECT kinds.n, kinds.base, kinds.element,
           row_number() OVER (ORDER BY md5(k.id || '|' || kinds.n), kinds.n) AS place,
           ('x' || substr(md5(k.id || '|element|' || kinds.n), 1, 4))::bit(16)::int % 8 AS affinity
    FROM kinds CROSS JOIN k
    WHERE kinds.element OR NOT EXISTS (SELECT 1 FROM lines l WHERE (l.e ->> k.typ) IN (kinds.n::text, kinds.name))),
  turns AS (
    SELECT l.o, row_number() OVER (ORDER BY CASE WHEN (l.e ->> k.typ) IN ('4', 'DamagePercent') THEN 4 ELSE 5 END, l.o) AS place
    FROM lines l CROSS JOIN k WHERE l.bad)
  SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM turns) THEN item ELSE
    jsonb_set(item, ARRAY[k.arr], (
      SELECT jsonb_agg(CASE WHEN p.n IS NULL THEN l.e ELSE l.e || jsonb_build_object(
               k.typ, p.n,
               k.aff, CASE WHEN p.element THEN p.affinity END,
               k.val, trim_scale(round((l.e ->> k.val)::numeric * p.base / 10, 4))) END ORDER BY l.o)
      FROM lines l LEFT JOIN turns t ON t.o = l.o LEFT JOIN picks p ON p.place = t.place)) END
  FROM k
$f$;

CREATE OR REPLACE FUNCTION ml_has_leaked(item jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE AS $f$
  SELECT EXISTS (SELECT 1 FROM jsonb_array_elements(
    CASE WHEN jsonb_typeof(COALESCE(item -> 'ExplicitAttributes', item -> 'explicitAttributes')) = 'array'
         THEN COALESCE(item -> 'ExplicitAttributes', item -> 'explicitAttributes') ELSE '[]'::jsonb END) l WHERE ml_is_leaked(l))
$f$;

-- The ledger: every granted item, as text.
UPDATE ""ItemGrants"" SET ""ItemJson"" = ml_reroll_leaked(""ItemJson""::jsonb)::text
WHERE CASE WHEN ""ItemJson"" LIKE '{%' THEN ml_has_leaked(""ItemJson""::jsonb) ELSE false END;

-- The Bazaar's copy of a listed piece.
UPDATE ""MarketplaceListings"" SET ""ItemData"" = ml_reroll_leaked(""ItemData"") WHERE ml_has_leaked(""ItemData"");

-- Stored saves: their inventory.
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{InventoryItems}', (
    SELECT jsonb_agg(ml_reroll_leaked(i) ORDER BY o) FROM jsonb_array_elements(""GameData"" -> 'InventoryItems') WITH ORDINALITY AS x(i, o)))
WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(""GameData"" -> 'InventoryItems') = 'array'
              THEN ""GameData"" -> 'InventoryItems' ELSE '[]'::jsonb END) i WHERE ml_has_leaked(i));

-- Runs not claimed yet: their planned drops.
UPDATE ""PveRuns"" SET ""DropsJson"" = (
    SELECT jsonb_agg(CASE WHEN jsonb_typeof(d -> 'item') = 'object' THEN jsonb_set(d, '{item}', ml_reroll_leaked(d -> 'item')) ELSE d END ORDER BY o)
    FROM jsonb_array_elements(""DropsJson""::jsonb) WITH ORDINALITY AS x(d, o))::text
WHERE CASE WHEN ""ClaimedAt"" IS NULL AND ""DropsJson"" LIKE '[{%'
      THEN EXISTS (SELECT 1 FROM jsonb_array_elements(""DropsJson""::jsonb) d WHERE ml_has_leaked(d -> 'item')) ELSE false END;

-- Auto reports: the client takes their pieces from here.
UPDATE ""AutoFightReports"" SET ""ItemsJson"" = (
    SELECT jsonb_agg(ml_reroll_leaked(i) ORDER BY o) FROM jsonb_array_elements(""ItemsJson""::jsonb) WITH ORDINALITY AS x(i, o))::text
WHERE CASE WHEN ""ItemsJson"" LIKE '[{%'
      THEN EXISTS (SELECT 1 FROM jsonb_array_elements(""ItemsJson""::jsonb) i WHERE ml_has_leaked(i)) ELSE false END;

DROP FUNCTION ml_has_leaked(jsonb);
DROP FUNCTION ml_reroll_leaked(jsonb);
DROP FUNCTION ml_is_leaked(jsonb);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
