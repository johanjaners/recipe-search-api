using RecipeSearch.Domain.Models;

namespace RecipeSearch.Baseline;

public record BaselineCase(
    string Label,
    string Input,
    InterpretedQuery Query,
    string[] ExpectedBaselineIds,
    string[] RelevantIds,
    string? ExcludedIngredient = null);

public static class BaselineFixture
{
    public const int Top = 10;

    public static IReadOnlyList<Recipe> Recipes { get; } =
    [
        Create("001", "Fish curry", "fish", "coconut milk"),
        Create("002", "Grilled fish", "fish", "lemon"),
        Create("003", "Peanut curry", "fish sauce", "rice", "peanuts"),
        Create("004", "Chicken rice", "chicken", "rice"),
        Create("005", "Tomato soup", "tomato"),
        Create("006", "Coconut dessert", "coconut milk powder")
    ];

    public static IReadOnlyList<BaselineCase> Cases { get; } =
    [
        new("exact", "fish", Query(["fish"]), ["001", "002", "003"], ["001", "002"]),
        new("partial", "coconut milk", Query(["coconut milk"]), ["001", "006"], ["001", "006"]),
        new("translated", "fisk curry", Query(["fish"], ["curry"], "sv", "fish curry"),
            ["001", "002", "003"], ["001", "003"]),
        new("hard-exclusion", "fish without peanuts", Query(["fish"]),
            ["001", "002", "003"], ["001", "002"], "peanuts")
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
