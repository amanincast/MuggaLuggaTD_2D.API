using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuggaLuggaTD_2D.API.Data;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Armour identity (shared 2.22.0, Mike 2026-12-12), for gear already owned. Flat evasion rolls at a base of 10, not 20, and
    /// each armour weight has its own defense, so a line a piece may no longer roll becomes one it may, at the same place in
    /// its range:
    /// <list type="bullet">
    /// <item>plate: evasion becomes Defense;</item>
    /// <item>leather: Defense becomes evasion;</item>
    /// <item>cloth: Defense and evasion become an aura shield;</item>
    /// <item>mail keeps both, at half (<c>IsHalf</c>).</item>
    /// </list>
    /// A piece that already has the line it should get takes another its pool allows, picked by a hash of its own id, so every
    /// stored copy of a piece becomes the same thing. Only ordinary lines change kind: gems, stars and rift-touches stay. A piece
    /// of no known name only has its flat evasion halved. Each line is scaled once, from its old base to its new one.
    /// <para>Data only, wherever an item is stored: the ledger (the truth a save is written back to), the Bazaar's copies, stored
    /// saves, open runs' planned drops and auto reports. <b>Run once</b>: a second run would halve evasion again. Not
    /// reversible, so Down does nothing: take a backup.</para>
    /// <para>In this order: stop the old API (it would roll the old lines, and write a piece back without its IsHalf), back up,
    /// run this, then start the new API. Started first, the new one would drop pieces this then converts again.</para>
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261213060000_ArmourIdentity")]
    public partial class ArmourIdentity : Migration
    {
        /// <summary>Each armour piece's weight as of this migration, from its class in ItemData.json. Names repeat across slots.</summary>
        public static readonly (int ItemType, string Name, string Weight)[] Weights =
        {
            (1, "Cap", "cloth"), (1, "SkullCap", "leather"), (1, "Hood", "cloth"), (1, "Coif", "mail"),
            (1, "Banded Cap", "leather"), (1, "Open Helm", "mail"), (1, "Helm", "mail"), (1, "Reinforced Helm", "plate"),
            (1, "Winged Helm", "plate"), (1, "Great Helm", "plate"),
            (2, "Vest", "cloth"), (2, "Tunic", "leather"), (2, "Jerkin", "leather"), (2, "Hauberk", "mail"),
            (2, "Breastplate", "plate"), (2, "Scale Mail", "mail"), (2, "Cuirass", "plate"), (2, "Plate Armor", "plate"),
            (2, "Full Plate", "plate"), (2, "Robe", "cloth"),
            (3, "Pants", "cloth"), (3, "Trousers", "leather"), (3, "Leggings", "leather"), (3, "Chausses", "mail"),
            (3, "Cuisses", "mail"), (3, "Greaves", "plate"), (3, "Tassets", "plate"), (3, "Plate Leggings", "plate"),
            (3, "Full Plate Legs", "plate"), (3, "Skirt", "cloth"),
            (4, "Sandals", "cloth"), (4, "Shoes", "leather"), (4, "Boots", "leather"), (4, "Heavy Boots", "mail"),
            (4, "Greaves", "plate"), (4, "Sabatons", "plate"), (4, "Plated Boots", "plate"), (4, "War Boots", "mail"),
            (4, "Armored Boots", "plate"), (4, "Slippers", "cloth"),
            (5, "Wraps", "cloth"), (5, "Gloves", "cloth"), (5, "Bracers", "leather"), (5, "Vambraces", "mail"),
            (5, "Gauntlets", "mail"), (5, "Heavy Gauntlets", "plate"), (5, "Plated Gauntlets", "plate"),
            (5, "War Gauntlets", "plate"), (5, "Spiked Gauntlets", "plate"), (5, "Fingerless Gloves", "leather"),
        };

        private static string WeightRows => string.Join(", ", System.Linq.Enumerable.Select(Weights,
            w => $"({w.ItemType}, '{w.Name.Replace("'", "''")}', '{w.Weight}')"));

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
-- One item, in either casing (a run's drops write camelCase, everything else PascalCase).
CREATE OR REPLACE FUNCTION ml_armour_identity(item jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $f$
  WITH k AS (
    SELECT pascal,
           CASE WHEN pascal THEN 'ExplicitAttributes' ELSE 'explicitAttributes' END AS arr,
           CASE WHEN pascal THEN 'Type' ELSE 'type' END AS typ,
           CASE WHEN pascal THEN 'Value' ELSE 'value' END AS val,
           CASE WHEN pascal THEN 'AffinityType' ELSE 'affinityType' END AS aff,
           CASE WHEN pascal THEN 'IsHalf' ELSE 'isHalf' END AS half,
           COALESCE(item ->> 'Id', item ->> 'id', '') AS id,
           COALESCE(item ->> 'ItemName', item ->> 'itemName', '') AS name,
           CASE COALESCE(item ->> 'ItemType', item ->> 'itemType', '')
             WHEN 'Helmet' THEN '1' WHEN 'BodyArmor' THEN '2' WHEN 'LegArmor' THEN '3' WHEN 'Boots' THEN '4' WHEN 'Gloves' THEN '5'
             ELSE COALESCE(item ->> 'ItemType', item ->> 'itemType', '') END AS slot
    FROM (SELECT item ? 'ExplicitAttributes' AS pascal) p),
  w AS (
    SELECT (SELECT r.weight FROM (VALUES " + WeightRows + @") AS r(slot, name, weight)
            WHERE r.slot::text = k.slot AND r.name = k.name) AS weight FROM k),
  -- The three body defenses and their old bases (ItemAttributeRoller.GetBaseMaxValue before 2.22.0).
  lines AS (
    SELECT x.e, x.o,
           CASE x.e ->> k.typ WHEN '0' THEN 0 WHEN 'Health' THEN 0
             WHEN '1' THEN 1 WHEN 'IncreasedDefensePercent' THEN 1
             WHEN '2' THEN 2 WHEN 'EvasionFlat' THEN 2
             WHEN '3' THEN 3 WHEN 'EvasionPercent' THEN 3 END AS t,
           COALESCE(x.e ->> 'Gem', x.e ->> 'gem', '') = '' AND jsonb_typeof(x.e -> k.val) = 'number' AS loose,
           COALESCE(x.e ->> 'IsInfluenceBonus', x.e ->> 'isInfluenceBonus', 'false') <> 'true'
             AND COALESCE(x.e ->> 'IsRiftTouched', x.e ->> 'isRiftTouched', 'false') <> 'true' AS own
    FROM k, jsonb_array_elements(CASE WHEN jsonb_typeof(item -> k.arr) = 'array' THEN item -> k.arr ELSE '[]'::jsonb END)
         WITH ORDINALITY AS x(e, o)),
  marked AS (
    SELECT l.*, CASE l.t WHEN 1 THEN 5.0 WHEN 2 THEN 20.0 WHEN 3 THEN 3.0 END AS old_base,
           l.loose AND l.own AND (
             (w.weight = 'plate' AND l.t IN (2, 3)) OR (w.weight = 'leather' AND l.t = 1) OR (w.weight = 'cloth' AND l.t IN (1, 2, 3))) AS leaves,
           COALESCE(l.loose AND l.own AND w.weight = 'mail' AND l.t IN (1, 2, 3)
             AND COALESCE(l.e ->> 'IsHalf', l.e ->> 'isHalf', 'false') <> 'true', false) AS halves
    FROM lines l CROSS JOIN w),
  turns AS (SELECT o, row_number() OVER (ORDER BY o) AS place FROM marked WHERE leaves),
  -- What each weight's pool rolls now, its own defense first.
  kinds(weight, n, base, element, first) AS (VALUES
    ('plate', 1, 5.0, false, 1), ('plate', 0, 20.0, false, 9), ('plate', 11, 10.0, true, 9), ('plate', 13, 5.0, true, 9),
    ('leather', 2, 10.0, false, 1), ('leather', 3, 3.0, false, 2), ('leather', 0, 20.0, false, 9), ('leather', 11, 10.0, true, 9), ('leather', 13, 5.0, true, 9),
    ('cloth', 6, 15.0, false, 1), ('cloth', 0, 20.0, false, 9), ('cloth', 11, 10.0, true, 9), ('cloth', 13, 5.0, true, 9)),
  picks AS (
    SELECT q.n, q.base, q.element,
           row_number() OVER (ORDER BY q.first, md5(k.id || '|armour|' || q.n), q.n) AS place,
           ('x' || substr(md5(k.id || '|armour-element|' || q.n), 1, 4))::bit(16)::int % 8 AS affinity
    FROM kinds q JOIN w ON w.weight = q.weight CROSS JOIN k
    WHERE q.element OR NOT EXISTS (SELECT 1 FROM marked m WHERE m.t = q.n AND m.loose AND m.own AND NOT m.leaves))
  SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM marked WHERE leaves OR halves OR (t = 2 AND loose)) THEN item ELSE
    jsonb_set(item, ARRAY[k.arr], (
      SELECT jsonb_agg(CASE
               WHEN p.n IS NOT NULL THEN m.e || jsonb_build_object(
                 k.typ, p.n,
                 k.aff, CASE WHEN p.element THEN p.affinity END,
                 k.val, trim_scale(round((m.e ->> k.val)::numeric * p.base / m.old_base, 4)))
               WHEN m.halves THEN m.e || jsonb_build_object(
                 k.half, true,
                 k.val, trim_scale(round((m.e ->> k.val)::numeric * CASE WHEN m.t = 2 THEN 0.25 ELSE 0.5 END, 4)))
               WHEN m.t = 2 AND m.loose THEN m.e || jsonb_build_object(
                 k.val, trim_scale(round((m.e ->> k.val)::numeric * 0.5, 4)))
               ELSE m.e END ORDER BY m.o)
      FROM marked m LEFT JOIN turns t ON t.o = m.o LEFT JOIN picks p ON p.place = t.place)) END
  FROM k
$f$;

-- The ledger: every granted item, as text.
UPDATE ""ItemGrants"" SET ""ItemJson"" = ml_armour_identity(""ItemJson""::jsonb)::text
WHERE CASE WHEN ""ItemJson"" LIKE '{%' THEN ml_armour_identity(""ItemJson""::jsonb) IS DISTINCT FROM ""ItemJson""::jsonb ELSE false END;

-- The Bazaar's copy of a listed piece.
UPDATE ""MarketplaceListings"" SET ""ItemData"" = ml_armour_identity(""ItemData"")
WHERE ml_armour_identity(""ItemData"") IS DISTINCT FROM ""ItemData"";

-- Stored saves: their inventory.
UPDATE ""PlayerGameData"" SET ""GameData"" = jsonb_set(""GameData"", '{InventoryItems}', (
    SELECT jsonb_agg(ml_armour_identity(i) ORDER BY o) FROM jsonb_array_elements(""GameData"" -> 'InventoryItems') WITH ORDINALITY AS x(i, o)))
WHERE CASE WHEN jsonb_typeof(""GameData"" -> 'InventoryItems') = 'array' THEN jsonb_array_length(""GameData"" -> 'InventoryItems') > 0 ELSE false END;

-- Runs not claimed yet: their planned drops.
UPDATE ""PveRuns"" SET ""DropsJson"" = (
    SELECT jsonb_agg(CASE WHEN jsonb_typeof(d -> 'item') = 'object' THEN jsonb_set(d, '{item}', ml_armour_identity(d -> 'item')) ELSE d END ORDER BY o)
    FROM jsonb_array_elements(""DropsJson""::jsonb) WITH ORDINALITY AS x(d, o))::text
WHERE ""ClaimedAt"" IS NULL AND ""DropsJson"" LIKE '[{%';

-- Auto reports: the client takes their pieces from here.
UPDATE ""AutoFightReports"" SET ""ItemsJson"" = (
    SELECT jsonb_agg(ml_armour_identity(i) ORDER BY o) FROM jsonb_array_elements(""ItemsJson""::jsonb) WITH ORDINALITY AS x(i, o))::text
WHERE ""ItemsJson"" LIKE '[{%';

DROP FUNCTION ml_armour_identity(jsonb);
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
