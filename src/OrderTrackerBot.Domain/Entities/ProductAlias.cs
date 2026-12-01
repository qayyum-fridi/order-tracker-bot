namespace OrderTrackerBot.Domain.Entities;

/// <summary>
/// A name THIS seller uses for one of their products ("lawn" = "Lawn Suit"), learned only when the seller said so (the order question "2 = another name
/// for an existing product"). Never shared between sellers. <see cref="Alias"/> is stored lower-case with single spaces; one alias points to one product.
/// </summary>
public class ProductAlias
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public int ProductId { get; set; }
    public Product? Product { get; set; }
    public required string Alias { get; set; }
    /// <summary>How many times the seller approved this mapping (a different mapping for the same alias restarts it at 1).</summary>
    public int ApprovedCount { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
