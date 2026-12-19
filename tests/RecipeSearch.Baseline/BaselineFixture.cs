using RecipeSearch.Domain.Models;

namespace RecipeSearch.Baseline;

public record BaselineCase(
    string Label,
    string Category,
    string Input,
    InterpretedQuery Query,
    string[] ExpectedBaselineIds,
    string[] RelevantIds,
    string? ExcludedIngredient = null);

public static class BaselineFixture
{
    public const int Top = 5;

    // Recipes 001-006 and cases 1-4 are the RS-01 fixture. Recipes 007-016 and cases 5-12 were added for RS-03A.
    public static IReadOnlyList<Recipe> Recipes { get; } =
    [
        Create("001", "Fish curry", "fish", "coconut milk"),
        Create("002", "Grilled fish", "fish", "lemon"),
        Create("003", "Peanut curry", "fish sauce", "rice", "peanuts"),
        Create("004", "Chicken rice", "chicken", "rice"),
        Create("005", "Tomato soup", "tomato"),
        Create("006", "Coconut dessert", "coconut milk powder"),
        Create("007", "Köttbullar med gräddsås", "köttfärs", "grädde", "ströbröd"),
        Create("008", "Pannkakor", "mjölk", "ägg", "vetemjöl"),
        Create("009", "Ärtsoppa", "gula ärtor", "fläsk", "lök"),
        Create("010", "Lax med dill", "lax", "dill", "citron"),
        Create("011", "Salmon pasta", "salmon", "pasta", "cream"),
        Create("012", "Beef stew", "beef chuck", "onion", "red wine"),
        Create("013", "Mushroom risotto", "mushroom", "rice", "parmesan"),
        Create("014", "Lingonberry jam", "lingonberries", "sugar"),
        Create("015", "Svampsoppa", "svamp", "grädde", "timjan"),
        Create("016", "Chickpea salad", "chickpeas", "cucumber", "lemon")
    ];

    // RelevantIds are labels from fixture content and query intent, written before any measurement.
    // ExpectedBaselineIds pins the current deterministic ranker output.
    public static IReadOnlyList<BaselineCase> Cases { get; } =
    [
        new("exact", "exact", "fish", Query(["fish"]), ["001", "002", "003"], ["001", "002"]),
        new("partial", "exact", "coconut milk", Query(["coconut milk"]), ["001", "006"], ["001", "006"]),
        new("translated", "swedish", "fisk curry", Query(["fish"], ["curry"], "sv", "fish curry"),
            ["001", "002", "003"], ["001", "003"]),
        new("hard-exclusion", "exact", "fish without peanuts", Query(["fish"]),
            ["001", "002", "003"], ["001", "002"], "peanuts"),
        new("sv-salmon-dill", "swedish", "recept med lax och dill",
            Query(["salmon", "dill"], language: "sv", translated: "recipe with salmon and dill"),
            ["010", "011"], ["010", "011"]),
        new("sv-pancakes", "swedish", "pannkakor",
            Query([], ["pannkakor"], "sv", "pancakes"), ["008"], ["008"]),
        new("sv-meatballs-cream", "swedish", "köttbullar med grädde",
            Query(["cream"], ["köttbullar"], "sv", "meatballs with cream"), ["011", "007"], ["007"]),
        new("synonym-minced-meat", "synonym", "ground beef", Query(["ground beef"]), ["012"], ["007"]),
        new("synonym-mushroom-soup", "synonym", "mushroom soup",
            Query(["mushroom"], ["soup"]), ["013", "005"], ["015"]),
        new("synonym-garbanzo", "synonym", "garbanzo beans", Query(["garbanzo beans"]), [], ["016"]),
        new("exact-lingonberries", "exact", "lingonberries", Query(["lingonberries"]), ["014"], ["014"]),
        new("exact-parmesan", "exact", "parmesan", Query(["parmesan"]), ["013"], ["013"])
    ];

    private static Recipe Create(string id, string name, params string[] ingredients) => new()
    {
        Id = id,
        Name = name,
        Ingredients = ingredients,
        IngredientsRaw = string.Join("\n", ingredients)
    };

    private static InterpretedQuery Query(
        string[] ingredients, string[]? keywords = null, string language = "en", string translated = "") => new()
    {
        Ingredients = ingredients,
        Keywords = keywords ?? [],
        DetectedLanguage = language,
        TranslatedQuery = translated
    };
}
