namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// The one unit vocabulary for order lines, catalog lines, stock and imports: "2 than lawn", "20 watt charger", "2 katta chawal".
/// Every word maps to one canonical unit. Only <see cref="Normalize"/> reads it, so the parser, the walk-in sales and the import agree.
/// </summary>
public static class UnitRegistry
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // Weight and volume.
        ["kg"] = "kg", ["kgs"] = "kg", ["kilo"] = "kg", ["kilogram"] = "kg", ["kilograms"] = "kg",
        ["g"] = "gram", ["gm"] = "gram", ["gms"] = "gram", ["gram"] = "gram", ["grams"] = "gram",
        ["l"] = "liter", ["ltr"] = "liter", ["liter"] = "liter", ["litre"] = "liter", ["liters"] = "liter",
        ["ml"] = "ml", ["millilitre"] = "ml", ["milliliter"] = "ml",
        ["tola"] = "tola", ["tolas"] = "tola",
        // Counts and packs.
        ["dozen"] = "dozen", ["darjan"] = "dozen", ["dz"] = "dozen", ["dzn"] = "dozen",
        ["pack"] = "pack", ["packs"] = "pack", ["packet"] = "pack", ["packets"] = "pack", ["pkt"] = "pack", ["pkts"] = "pack",
        ["pc"] = "piece", ["pcs"] = "piece", ["piece"] = "piece", ["pieces"] = "piece", ["pic"] = "piece", ["pics"] = "piece",
        ["set"] = "set", ["sets"] = "set", ["pair"] = "pair", ["pairs"] = "pair", ["box"] = "box", ["boxes"] = "box",
        ["bag"] = "bag", ["bags"] = "bag", ["bori"] = "bag", ["carton"] = "carton",
        ["katta"] = "katta", ["kattay"] = "katta", ["dabba"] = "dabba", ["dabbay"] = "dabba", ["dibba"] = "dabba",
        ["half"] = "half", ["full"] = "full",
        ["bottle"] = "bottle", ["bottles"] = "bottle", ["pouch"] = "pouch", ["pouches"] = "pouch", ["sachet"] = "sachet", ["sachets"] = "sachet",
        ["strip"] = "strip", ["strips"] = "strip", ["jar"] = "jar", ["jars"] = "jar", ["tube"] = "tube", ["tubes"] = "tube",
        ["roll"] = "roll", ["rolls"] = "roll", ["bundle"] = "bundle", ["tray"] = "tray", ["plate"] = "plate",
        // Cloth.
        ["thaan"] = "thaan", ["thaans"] = "thaan", ["taan"] = "thaan", ["taans"] = "thaan", ["than"] = "thaan", ["thans"] = "thaan",
        ["m"] = "meter", ["meter"] = "meter", ["metre"] = "meter", ["meters"] = "meter",
        ["yard"] = "yard", ["yards"] = "yard", ["yd"] = "yard", ["gaz"] = "gaz", ["gaz."] = "gaz",
        ["ft"] = "ft", ["feet"] = "ft", ["foot"] = "ft",
        // Electronics.
        ["watt"] = "watt", ["watts"] = "watt", ["w"] = "watt",
        // Container words. "tin" is a unit only after a number ("2 tin ghee"); see SpokenNumbers for the spoken number 3.
        ["tin"] = "tin", ["tins"] = "tin",
    };

    /// <summary>The canonical unit for a unit word (any case, plural or not); null when the word is not a unit.</summary>
    public static string? Normalize(string raw)
    {
        var word = raw.Trim();
        if (word.Length == 0) return null;
        if (Aliases.TryGetValue(word, out var unit)) return unit;
        var singular = word.TrimEnd('s');
        return singular.Length > 1 && Aliases.TryGetValue(singular, out var fromSingular) ? fromSingular : null;
    }
}
