using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

internal static class HashtagSuggestions
{
    // Same category fallbacks as the original CrossPost hashtag rules.
    private static readonly HashSet<string> Broad =
    [
        "accipitrid", "amphibian", "animal_humanoid", "anthro", "anuran", "arthropod", "avian",
        "bird", "bovid", "bovine", "camelid", "canid", "canid_humanoid", "canine",
        "canis", "caprine", "cervid", "cetacean", "chiropteran", "dinosaur", "elephantid",
        "equid", "equine", "felid", "felid_humanoid", "feline", "feral", "fictional_species",
        "fish", "galliform", "giraffid", "haplorhine", "herpestid", "hippopotamid", "human",
        "humanoid", "hyaenid", "hybrid", "insect", "lagomorph", "leporid", "lizard",
        "mammal", "mammal_humanoid", "marine", "marsupial", "monotreme", "murid", "murine",
        "mustelid", "musteline", "mythological_canine", "mythological_creature", "pantherine", "passerine", "pinniped",
        "prehistoric_species", "primate", "proboscidean", "procyonid", "reptile", "rodent", "scalie",
        "sciurid", "squamate", "suid", "taur", "theropod", "toothed_whale", "ursid",
        "viverrid", "vulpine",
    ];
    private static readonly HashSet<string> Species =
    [
        "alpaca", "angel", "ant", "arctic_fox", "avali", "badger", "bat",
        "bear", "bee", "boar", "border_collie", "camel", "cat", "cheetah",
        "chinchilla", "civet", "corgi", "cougar", "cow", "coyote", "crocodile",
        "crow", "deer", "demon", "dingo", "dobermann", "dog", "dolphin",
        "domestic_cat", "domestic_dog", "domestic_rabbit", "dragon", "dragonfly", "eagle", "eastern_dragon",
        "elephant", "fennec", "fennec_fox", "ferret", "fox", "frog", "gecko",
        "german_shepherd", "giraffe", "goat", "goo_creature", "gray_wolf", "gryphon", "hamster",
        "hare", "hawk", "hedgehog", "hellhound", "hippopotamus", "horse", "husky",
        "hyena", "imp", "jackal", "jaguar", "kangaroo", "kitsune", "koala",
        "kobold", "leopard", "lion", "lizard", "llama", "lynx", "maned_wolf",
        "meerkat", "mink", "mongoose", "moth", "mouse", "nine-tailed_fox", "opossum",
        "orca", "otter", "owl", "panda", "pegasus", "phoenix", "pig",
        "pony", "possum", "protogen", "rabbit", "raccoon", "rat", "red_fox",
        "red_panda", "rhinoceros", "sergal", "shark", "sheep", "skunk", "slime",
        "snake", "snow_leopard", "spider", "squirrel", "succubus", "synth_(vader-san)", "tanuki",
        "tiger", "unicorn", "weasel", "werewolf", "western_dragon", "wolf", "wolverine",
        "wyvern", "zebra",
    ];
    private static readonly Dictionary<string, string> Alias = new()
    {
        ["domestic_cat"] = "cat",
        ["domestic_dog"] = "dog",
        ["red_fox"] = "fox",
        ["arctic_fox"] = "fox",
        ["fennec_fox"] = "fennec",
        ["gray_wolf"] = "wolf",
        ["domestic_rabbit"] = "rabbit",
        ["domestic_ferret"] = "ferret",
        ["house_mouse"] = "mouse",
        ["domestic_pig"] = "pig",
        ["domestic_goat"] = "goat",
        ["domestic_sheep"] = "sheep",
    };

    internal static Dictionary<string, string> Categories(string data)
    {
        var result = new Dictionary<string, string>();
        foreach (var site in new[] { "e621", "e6ai" })
        {
            var path = Path.Combine(data, "trends", site, "meta.json");
            if (!File.Exists(path)) continue;
            try
            {
                using var file = File.OpenRead(path);
                using var json = JsonDocument.Parse(file);
                if (json.RootElement.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Object)
                    foreach (var entry in categories.EnumerateObject())
                        if (entry.Value.ValueKind == JsonValueKind.String) result[entry.Name] = entry.Value.GetString()!;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return result;
    }

    internal static string Build(Draft draft, Dictionary<string, float> scores, Dictionary<string, string> categories)
    {
        var settings = draft.HashtagSettings ?? new();
        var chosen = BooruClient.Tags("", string.Join(" ", Enumerable.Range(0, draft.Images.Length).Select(draft.BooruTagsFor)));
        string? Category(string t) => categories.GetValueOrDefault(t) ??
            (Species.Contains(t) ? "species" : t.Contains("_(") && t.EndsWith(')') && !t.EndsWith("_(artwork)") ? "character" : null);
        var result = new List<string>();
        void Add(string text)
        {
            foreach (var word in Regex.Split(text, @"[\s,;]+"))
            {
                var name = PublicationHashtags.NormalizeTag(Alias.GetValueOrDefault(word, word));
                if (name != "" && result.Count < 15 && !result.Contains(name)) result.Add(name);
            }
        }
        Add(draft.ContentLabel switch { "sfw" => settings.Safe, "erotic" => settings.Erotic, _ => settings.Explicit });
        foreach (var name in chosen.Where(t => Category(t) == "character")) Add(name);
        foreach (var name in chosen.Where(t => Category(t) is "copyright" or "franchise")) Add(name);
        foreach (var name in chosen.Concat(scores.Where(pair => pair.Value >= 0.5f).OrderByDescending(pair => pair.Value).Select(pair => pair.Key))
                     .Where(t => Category(t) == "species" && !Broad.Contains(t)).Select(t => Alias.GetValueOrDefault(t, t)).Distinct().Take(3))
            Add(name);
        Add(settings.Constant);
        return string.Join(" ", result.Select(t => "#" + t));
    }
}
