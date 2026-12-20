using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Api.Data;

public class RecipeDbContext(DbContextOptions<RecipeDbContext> options) : DbContext(options)
{
    public DbSet<Recipe> Recipes => Set<Recipe>();
    public DbSet<AiAttemptQuota> AiAttemptQuotas => Set<AiAttemptQuota>();
    public DbSet<RecipeEmbedding> RecipeEmbeddings => Set<RecipeEmbedding>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");

        var ingredientsComparer = new ValueComparer<IReadOnlyList<string>>(
            (left, right) => left != null && right != null && left.SequenceEqual(right),
            value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
            value => value.ToList());

        modelBuilder.Entity<Recipe>(entity =>
        {
            entity.HasKey(recipe => recipe.Id);
            entity.Property(recipe => recipe.Id).ValueGeneratedNever();
            entity.Property(recipe => recipe.Name).IsRequired();
            entity.Property(recipe => recipe.IngredientsRaw).IsRequired();
            entity.Property(recipe => recipe.Ingredients)
                .HasColumnType("jsonb")
                .HasConversion(
                    ingredients => JsonSerializer.Serialize(ingredients, (JsonSerializerOptions?)null),
                    ingredients => JsonSerializer.Deserialize<List<string>>(ingredients, (JsonSerializerOptions?)null)
                        ?? new List<string>())
                .Metadata.SetValueComparer(ingredientsComparer);
            entity.Property(recipe => recipe.Url).IsRequired(false);
            entity.Property(recipe => recipe.CookTime).IsRequired(false);
            entity.Property(recipe => recipe.PrepTime).IsRequired(false);
            entity.Property(recipe => recipe.Source).IsRequired(false);
            entity.Property(recipe => recipe.RecipeYield).IsRequired(false);
        });

        modelBuilder.Entity<AiAttemptQuota>(entity =>
        {
            entity.HasKey(quota => quota.Id);
            entity.Property(quota => quota.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<RecipeEmbedding>(entity =>
        {
            entity.HasKey(embedding => embedding.RecipeId);
            entity.Property(embedding => embedding.RecipeId).ValueGeneratedNever();
            entity.Property(embedding => embedding.Embedding)
                .HasColumnType($"vector({RecipeEmbedding.Dimensions})")
                .IsRequired();
            entity.Property(embedding => embedding.ModelId).HasMaxLength(200).IsRequired();
            entity.Property(embedding => embedding.InputHash).HasMaxLength(64).IsRequired();
            entity.HasOne<Recipe>()
                .WithMany()
                .HasForeignKey(embedding => embedding.RecipeId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
