using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Evasion by class (shared 2.94.0, Mike 2026-12-28), for gear already owned. Only leather, mail, bows, crossbows and quivers roll evasion
    /// now, so an evasion line anywhere else becomes one the piece may roll, at the same place in its range:
    /// <list type="bullet">
    /// <item>other weapons, spellbooks and grimoires: flat evasion becomes flat damage, evasion % damage %;</item>
    /// <item>shields: Defense; damage % if the piece has a Defense line already;</item>
    /// <item>rings, amulets, bracelets and capes: a resistance, flat or %.</item>
    /// </list>
    /// The element comes from a hash of the piece's id and the line's place, so every stored copy of a piece becomes the same thing.
    /// <para>Data only, wherever an item is stored: the ledger (the truth a save is written back to), the Bazaar's copies, stored saves, auto
    /// reports and every planned drop. Safe to run twice: a converted piece has no evasion left. Not reversible, so Down does nothing:
    /// take a backup.</para>
    /// <para>In this order: stop the old API (it would roll the old lines), back up, run this, then start the new API.</para>
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261228230000_EvasionByClass")]
    public partial class EvasionByClass : Migration
    {
        /// <summary>The weapons and offhands that keep evasion (type 11 or 12 in ItemData.json), as of this migration.</summary>
        public static readonly string[] Keeps = { "Bow", "Crossbow", "Quiver", "Hunter's Quiver" };

        /// <summary>The offhands that roll Defense in its place.</summary>
        public static readonly string[] Shields = { "Buckler", "Kite Shield" };

        private static string Names(string[] names) =>
            string.Join(", ", System.Linq.Enumerable.Select(names, n => $"'{n.Replace("'", "''")}'"));

        /// <summary>The two functions, on their own so a test can ask them about one piece.</summary>
        public static string Functions => @"
-- One item, in either casing (planned drops write camelCase, everything else PascalCase).
CREATE OR REPLACE FUNCTION ml_evasion_by_class(item jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $f$
  WITH k AS (
    SELECT CASE WHEN pascal THEN 'ExplicitAttributes' ELSE 'explicitAttributes' END AS arr,
           CASE WHEN pascal THEN 'Type' ELSE 'type' END AS typ,
           CASE WHEN pascal THEN 'Value' ELSE 'value' END AS val,
           CASE WHEN pascal THEN 'AffinityType' ELSE 'affinityType' END AS aff,
           COALESCE(item ->> 'Id', item ->> 'id', '') AS id,
           COALESCE(item ->> 'ItemName', item ->> 'itemName', '') AS name,
           COALESCE(item ->> 'ItemType', item ->> 'itemType', '') AS slot
    FROM (SELECT item ? 'ExplicitAttributes' AS pascal) p),
  w AS (
    SELECT CASE
             WHEN k.slot IN ('6', 'Ring', '7', 'Amulet', '8', 'Bracelet', '13', 'Cape') THEN 'worn'
             WHEN k.slot IN ('11', 'Weapon', '12', 'Offhand') AND k.name IN (" + Names(Keeps) + @") THEN NULL
             WHEN k.slot IN ('12', 'Offhand') AND k.name IN (" + Names(Shields) + @") THEN 'shield'
             WHEN k.slot IN ('11', 'Weapon', '12', 'Offhand') THEN 'arm' END AS kind FROM k),
  lines AS (
    SELECT x.e, x.o,
           CASE x.e ->> k.typ WHEN '1' THEN 1 WHEN 'IncreasedDefensePercent' THEN 1
             WHEN '2' THEN 2 WHEN 'EvasionFlat' THEN 2 WHEN '3' THEN 3 WHEN 'EvasionPercent' THEN 3 END AS t,
           jsonb_typeof(x.e -> k.val) = 'number' AND COALESCE(x.e ->> 'Gem', x.e ->> 'gem', '') = '' AS counted   -- an Onyx's Defense is the gem's, not a line of the piece
    FROM k, jsonb_array_elements(CASE WHEN jsonb_typeof(item -> k.arr) = 'array' THEN item -> k.arr ELSE '[]'::jsonb END)
         WITH ORDINALITY AS x(e, o)),
  marked AS (
    SELECT l.*, COALESCE(w.kind IS NOT NULL AND l.t IN (2, 3) AND l.counted, false) AS leaves,
           w.kind = 'shield' AND NOT EXISTS (SELECT 1 FROM lines d WHERE d.t = 1 AND d.counted)
             AND l.o = (SELECT min(f.o) FROM lines f WHERE f.t IN (2, 3) AND f.counted) AS to_defense,
           w.kind
    FROM lines l CROSS JOIN w),
  -- n: what the line becomes; factor: its new base over its old one (ItemAttributeRoller.GetBaseMaxValue at 2.94.0).
  turned AS (
    SELECT m.*,
           CASE WHEN m.to_defense THEN 1 WHEN m.kind = 'shield' THEN 12
                WHEN m.kind = 'arm' THEN CASE m.t WHEN 2 THEN 10 ELSE 12 END
                ELSE CASE m.t WHEN 2 THEN 11 ELSE 13 END END AS n,
           CASE WHEN m.to_defense THEN 5.0 WHEN m.kind = 'shield' THEN 3.0
                WHEN m.kind = 'arm' THEN CASE m.t WHEN 2 THEN 1.5 ELSE 3.0 END
                ELSE CASE m.t WHEN 2 THEN 10.0 ELSE 5.0 END END / CASE m.t WHEN 2 THEN 10.0 ELSE 3.0 END AS factor
    FROM marked m)
  SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM marked WHERE leaves) THEN item ELSE
    jsonb_set(item, ARRAY[k.arr], (
      SELECT jsonb_agg(CASE WHEN m.leaves THEN m.e || jsonb_build_object(
                 k.typ, m.n,
                 k.aff, CASE WHEN m.n >= 10 THEN ('x' || substr(md5(k.id || '|evasion|' || m.o), 1, 4))::bit(16)::int % 8 END,
                 k.val, trim_scale(round((m.e ->> k.val)::numeric * m.factor, 4)))
               ELSE m.e END ORDER BY m.o)
      FROM turned m)) END
  FROM k
$f$;

-- Every item within a document, however deep: drops are kept as a list, or by place, or by refill and place.
CREATE OR REPLACE FUNCTION ml_evasion_within(doc jsonb) RETURNS jsonb LANGUAGE plpgsql IMMUTABLE AS $f$
BEGIN
  IF jsonb_typeof(doc) = 'array' THEN
    RETURN COALESCE((SELECT jsonb_agg(ml_evasion_within(e) ORDER BY o) FROM jsonb_array_elements(doc) WITH ORDINALITY AS x(e, o)), doc);
  ELSIF jsonb_typeof(doc) = 'object' THEN
    IF doc ? 'ExplicitAttributes' OR doc ? 'explicitAttributes' THEN RETURN ml_evasion_by_class(doc); END IF;
    RETURN COALESCE((SELECT jsonb_object_agg(key, ml_evasion_within(value)) FROM jsonb_each(doc)), doc);
  END IF;
  RETURN doc;
END $f$;
";

        /// <summary>A text column that holds items, or drops with items in them; NULL and empty stay.</summary>
        private static string TextColumn(string table, string column) => $@"
UPDATE ""{table}"" SET ""{column}"" = ml_evasion_within(""{column}""::jsonb)::text
WHERE CASE WHEN ""{column}"" ~* '""explicitAttributes""'
  THEN ml_evasion_within(""{column}""::jsonb) IS DISTINCT FROM ""{column}""::jsonb ELSE false END;
";

        /// <summary>Runs <c>ml_evasion_within</c>, or the like-named walk of another migration, over every column that holds an item. Never change it once
        /// released: a later column goes in the migration that needs it.</summary>
        internal static string Everywhere(string within) => (TextColumn("ItemGrants", "ItemJson")
                + @"
UPDATE ""MarketplaceListings"" SET ""ItemData"" = ml_evasion_within(""ItemData"")
WHERE ml_evasion_within(""ItemData"") IS DISTINCT FROM ""ItemData"";

-- A siege between players: its guards, frozen with what they wore.
UPDATE ""BaseSieges"" SET ""Frozen"" = ml_evasion_within(""Frozen"")
WHERE ml_evasion_within(""Frozen"") IS DISTINCT FROM ""Frozen"";

-- Stored saves: their inventory.
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{InventoryItems}', ml_evasion_within(""GameData"" -> 'InventoryItems'))
WHERE CASE WHEN jsonb_typeof(""GameData"" -> 'InventoryItems') = 'array'
  THEN ml_evasion_within(""GameData"" -> 'InventoryItems') IS DISTINCT FROM ""GameData"" -> 'InventoryItems' ELSE false END;

-- The older shape of a save, which the ledger still reads.
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{ItemInventory,Items}', ml_evasion_within(""GameData"" #> '{ItemInventory,Items}'))
WHERE CASE WHEN jsonb_typeof(""GameData"" #> '{ItemInventory,Items}') = 'array'
  THEN ml_evasion_within(""GameData"" #> '{ItemInventory,Items}') IS DISTINCT FROM ""GameData"" #> '{ItemInventory,Items}' ELSE false END;

-- Every run, closed ones too: the plan of one given up or lost together is carried to the next try (WorldPveService.Drops).
"
                + TextColumn("PveRuns", "DropsJson")
                + TextColumn("AutoFightReports", "ItemsJson")
                + TextColumn("RiftbornRegions", "DropsJson") + TextColumn("RiftbornRegions", "TopDropsJson")
                + TextColumn("RiftbornTravellers", "GateDropsJson")
                + TextColumn("UnderworldRegions", "DropsJson") + TextColumn("UnderworldRegions", "TopDropsJson")
                + TextColumn("FurnaceRuns", "LastAnswerJson")).Replace("ml_evasion_within", within);

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Functions + Everywhere("ml_evasion_within") + @"
DROP FUNCTION ml_evasion_within(jsonb);
DROP FUNCTION ml_evasion_by_class(jsonb);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
